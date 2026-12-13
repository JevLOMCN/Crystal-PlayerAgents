using ClientPackets;
using Shared;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PlayerAgents.Map;

public partial class BaseAI
{
    protected readonly GameClient Client;
    protected static readonly Random Random = new();
    private TrackedObject? _currentTarget;
    private Point? _searchDestination;
    private Point? _lostTargetLocation;
    private DateTime _nextTargetSwitchTime = DateTime.MinValue;
    private List<Point>? _currentRoamPath;
    private List<Point>? _lostTargetPath;
    private DateTime _nextPathFindTime = DateTime.MinValue;
    private MirDirection? _lastRoamDirection;
    private readonly Dictionary<string, DateTime> _groupRequestTimes = new();
    private int? _lastLeaderPathSteps;
    private readonly Dictionary<string, int> _memberPathStepCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _memberRegroupFailureCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _memberRegroupRetryTimes = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan GroupCombatGracePeriod = TimeSpan.FromSeconds(5);

    protected virtual TimeSpan TargetSwitchInterval => TimeSpan.FromSeconds(3);
    // Using HashSet for faster Contains checks
    protected static readonly HashSet<EquipmentSlot> OffensiveSlots = new()
    {
        EquipmentSlot.Weapon,
        EquipmentSlot.Necklace,
        EquipmentSlot.RingL,
        EquipmentSlot.RingR,
        EquipmentSlot.Stone
    };

    // Monsters with these AI values or an empty name are ignored when selecting a target
    internal static readonly HashSet<byte> IgnoredAIs = new() { 6, 58, 57, 56, 64, 80, 81, 82 };

    private const int NpcInteractionRange = Globals.DataRange;

    protected static bool IsOffensiveSlot(EquipmentSlot slot) => OffensiveSlots.Contains(slot);

    public BaseAI(GameClient client)
    {
        Client = client;
        Client.ItemScoreFunc = GetItemScore;
        InitTrading();
        Client.DesiredItemsProvider = () => DesiredItems;
        Client.AbortNpcWalk = () => NudgePriority;
        Client.MovementEntryRemoved += OnMovementEntryRemoved;
        Client.ExpRateSaved += OnExpRateSaved;
        Client.WhisperCommandReceived += OnWhisperCommand;
        Client.PickUpFailed += OnPickUpFailed;
        Client.MonsterHidden += OnMonsterHidden;
        Client.MonsterDied += OnMonsterDied;
        Client.PlayerDied += OnPlayerDied;
        Client.NpcTravelPaused += OnNpcTravelPaused;
        Client.WhisperReceived += OnWhisperReceived;

        Client.ScanInventoryForAutoStore();
    }

    private void OnMovementEntryRemoved()
    {
        _travelPath = null;
        _currentRoamPath = null;
        _searchDestination = null;
        _nextPathFindTime = DateTime.MinValue;
        _lastRoamDirection = null;
        _travelDestinationMap = null;
    }

    private void OnExpRateSaved(double rate)
    {
        if (rate <= 0)
        {
            _currentBestMap = null;
            _nextBestMapCheck = GameClock.UtcNow;
        }
    }

    private void OnWhisperCommand(string command)
    {
        if (command.Equals("sell", StringComparison.OrdinalIgnoreCase))
        {
            TriggerInventoryRefresh();
        }
        else if (command.Equals("tame", StringComparison.OrdinalIgnoreCase))
        {
            OnTameCommand();
        }
        else if (command.StartsWith("goto", StringComparison.OrdinalIgnoreCase) ||
                 command.StartsWith("bestmap", StringComparison.OrdinalIgnoreCase))
        {
            EnqueueNudge(command);
        }
    }

    // ---- Manual nudge: "goto [map] [x y]" (also "bestmap <map>") ----
    // Walks the bot onto an exact cell (e.g. an undiscovered door) and/or pins it to a map so
    // it can discover places it hasn't found yet. If the cell changes the map, the bot stays
    // on the new map for a while. Normal map selection resumes afterwards, and what it learns
    // (exp rate, movements) is stored like any other discovery.
    private static readonly TimeSpan NudgeDuration = TimeSpan.FromMinutes(40);
    private string? _nudgeMap;
    private string? _nudgeOriginMap;
    private Point? _nudgePoint;
    private DateTime _nudgeUntil = DateTime.MinValue;
    private int _nudgeFailures;

    private bool NudgeActive => _nudgeMap != null && GameClock.UtcNow < _nudgeUntil;

    private bool _nudgeSeenOrigin;

    /// <summary>True while a player instruction is queued or still being carried out (travelling to the map / walking to the cell).</summary>
    private bool NudgePriority
    {
        get
        {
            if (!_nudgeQueue.IsEmpty) return true;
            if (!NudgeActive) return false;
            if (_nudgePoint.HasValue) return true;
            string cur = Path.GetFileNameWithoutExtension(Client.CurrentMapFile) ?? string.Empty;
            return !string.Equals(cur, _nudgeMap, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Whispers arrive on the network thread; AI state must only change on the AI loop,
    // so commands are queued here and applied at the top of ProcessBestMapAsync.
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Command, bool DoorCell)> _nudgeQueue = new();

    private void EnqueueNudge(string command, bool doorCell = false) => _nudgeQueue.Enqueue((command, doorCell));

    private void ApplyNudge(string command, bool doorCell)
    {
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        string? mapName = null;
        if (tokens.Count > 0 && !int.TryParse(tokens[0], out _))
        {
            mapName = Path.GetFileNameWithoutExtension(tokens[0]);
            tokens.RemoveAt(0);
        }
        Point? point = null;
        if (tokens.Count >= 2 && int.TryParse(tokens[0].Trim(',', '(', ')'), out var x) &&
            int.TryParse(tokens[1].Trim(',', '(', ')'), out var y))
            point = new Point(x, y);

        if (mapName == null && point == null)
        {
            Client.Log("goto needs a map and/or x y");
            return;
        }
        string currentMap = Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
        _nudgeOriginMap = (mapName == null || doorCell) ? (mapName ?? currentMap) : null;
        _nudgeSeenOrigin = false;
        mapName ??= currentMap;
        if (string.IsNullOrEmpty(mapName)) return;
        if (!File.Exists(Path.Combine(MapManager.MapDirectory, mapName + ".map")))
        {
            Client.Log($"goto: unknown map {mapName}");
            return;
        }

        _nudgeMap = mapName;
        _nudgePoint = point;
        _nudgeUntil = GameClock.UtcNow + NudgeDuration;
        _nudgeFailures = 0;
        _currentBestMap = mapName;
        _nextBestMapCheck = _nudgeUntil;
        _travelPath = null;
        _travelDestinationMap = null;
        Client.Travelling = false;
        _travelPauseUntil = DateTime.MinValue;
        _currentRoamPath = null;
        _searchDestination = null;
        Client.Log($"Nudged to {mapName}" + (point.HasValue ? $" ({point.Value.X},{point.Value.Y})" : ""));
    }

    private void ClearNudge()
    {
        _nudgeMap = null;
        _nudgeOriginMap = null;
        _nudgePoint = null;
        _nudgeUntil = DateTime.MinValue;
    }

    /// <summary>Steps toward the nudge cell once on the right map; quits when reached or hopeless.</summary>
    private async Task ProcessNudgeWalkAsync()
    {
        _nudgeStepped = false;
        if (_nudgePoint == null || _nudgeMap == null) return;
        string current = Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
        if (!string.Equals(current, _nudgeMap, StringComparison.OrdinalIgnoreCase)) return;
        var map = Client.CurrentMap;
        if (map == null) return;
        var here = Client.CurrentLocation;
        var dest = _nudgePoint.Value;
        if (here == dest) { _nudgePoint = null; return; }

        // let fights happen first
        foreach (var obj in Client.TrackedObjects.Values)
            if (obj.Type == ObjectType.Monster && !obj.Dead && !obj.Hidden &&
                Functions.MaxDistance(here, obj.Location) <= 2)
                return;

        // keep one cached path; rebuild when stale, displaced, or exhausted
        if (_nudgePath == null || _nudgePath.Count <= 1 || _nudgePath[0] != here ||
            GameClock.UtcNow >= _nudgeRepathAt)
        {
            _nudgePath = await FindPathAsync(map, here, dest, 0, 0);
            _nudgeRepathAt = GameClock.UtcNow + TimeSpan.FromSeconds(15);
            if (_nudgePath.Count <= 1)
            {
                _nudgePath = null;
                if (++_nudgeFailures >= 8)
                {
                    Client.Log($"No path to nudge cell {dest.X},{dest.Y}, giving up");
                    _nudgePoint = null;
                }
                return;
            }
        }

        if (Client.MovementSavePending)
        {
            _nudgeStepped = true;   // just wait a tick; not a failure
            return;
        }

        bool moved = await MoveAlongPathAsync(_nudgePath, dest);
        if (moved)
        {
            _nudgeFailures = 0;
            _nudgeStepped = true;
        }
        else
        {
            _nudgePath = null;      // blocked: re-plan next tick
            if (++_nudgeFailures >= 12)
            {
                Client.Log($"Could not reach nudge cell {dest.X},{dest.Y}, giving up");
                _nudgePoint = null;
            }
        }
    }

    // True when the nudge walk issued/awaited a step this tick, so the rest of the AI loop must not also move.
    private bool _nudgeStepped;
    private List<Point>? _nudgePath;
    private DateTime _nudgeRepathAt = DateTime.MinValue;

    private void OnPickUpFailed()
    {
        var loc = Client.CurrentLocation;
        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type == ObjectType.Item && obj.Location == loc)
                IgnoreItem(obj.Location, obj.Name, ItemRetryDelay, linearIncrease: true);
        }
        if (_currentTarget != null &&
            _currentTarget.Type == ObjectType.Item &&
            _currentTarget.Location == loc)
        {
            _currentTarget = null;
        }
    }

    private void OnMonsterHidden(uint id)
    {
        IgnoreMonster(id);
        if (_currentTarget != null && _currentTarget.Id == id)
        {
            _currentTarget = null;
            _lostTargetLocation = null;
            _lostTargetPath = null;
            _currentRoamPath = null;
            _nextTargetSwitchTime = DateTime.MinValue;
            _nextPathFindTime = DateTime.MinValue;
        }
    }

    private void OnMonsterDied(uint id)
    {
        if (_currentTarget != null && _currentTarget.Id == id)
        {
            _currentTarget = null;
            _lostTargetLocation = null;
            _lostTargetPath = null;
            _currentRoamPath = null;
            _nextTargetSwitchTime = DateTime.MinValue;
            _nextPathFindTime = DateTime.MinValue;
        }
    }

    private void OnPlayerDied()
    {
        ClearNudge();
        _currentBestMap = null;
        _nextBestMapCheck = GameClock.UtcNow;
        Client.LeaveGroup();
    }

    private void OnNpcTravelPaused()
    {
        Client.Log("NPC destination is blocked, pausing travel");
        _travelPauseUntil = GameClock.UtcNow + TimeSpan.FromSeconds(10);
        Client.UpdateAction("roaming...");
    }

    // ---- One-off conversational whispers: "wru", "what are you doing", "you should go to D001" ----
    private static readonly HashSet<string> WhereAreYouPhrases = new()
    {
        "wru", "where are you", "where are u", "where r u", "where you", "where u"
    };
    private static readonly HashSet<string> WhatDoingPhrases = new()
    {
        "wuut", "wyd", "what are u up to", "what are you up to", "what are you doing", "what are u doing",
        "what u doing", "what you doing", "whatcha doing", "what ya doing"
    };

    private static string NormalizeChat(string s)
    {
        var chars = s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '(' || c == ')').ToArray();
        return string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private string CurrentMapTitle()
    {
        if (!string.IsNullOrEmpty(Client.CurrentMapName)) return Client.CurrentMapName;
        return Path.GetFileNameWithoutExtension(Client.CurrentMapFile) ?? "an unknown map";
    }

    private string DescribeActivity()
    {
        string map = CurrentMapTitle();
        if (Client.Dead) return $"I'm dead at {map}";
        string action = Client.CurrentAction ?? string.Empty;

        if (action.StartsWith("buying", StringComparison.OrdinalIgnoreCase))
        {
            var types = _pendingBuyTypes.Select(t => t.ToString()).ToList();
            return types.Count > 0
                ? $"I'm restocking items/{string.Join(", ", types)} at {map}"
                : $"I'm restocking items at {map}";
        }
        if (action.StartsWith("selling", StringComparison.OrdinalIgnoreCase)) return $"I'm selling items at {map}";
        if (action.StartsWith("repairing", StringComparison.OrdinalIgnoreCase)) return $"I'm getting my gear repaired at {map}";
        if (action.StartsWith("accessing storage", StringComparison.OrdinalIgnoreCase)) return $"I'm putting stuff in my storage at {map}";
        if (action.StartsWith("travelling", StringComparison.OrdinalIgnoreCase))
            return $"I'm {action.TrimEnd('.')} (currently at {map}, {Client.RandomTeleportCount} random teleports, " +
                   $"{(Client.RandomTeleportAllowedHere == false ? "not allowed here" : "allowed here")})";
        if (action.StartsWith("exploring npc", StringComparison.OrdinalIgnoreCase)) return $"I'm checking out an NPC at {map}";
        if (action.StartsWith("trading", StringComparison.OrdinalIgnoreCase)) return $"I'm {action} at {map}";
        if (action.StartsWith("reviving", StringComparison.OrdinalIgnoreCase)) return $"I'm reviving at {map}";
        if (action.StartsWith("harvesting", StringComparison.OrdinalIgnoreCase)) return $"I'm harvesting at {map}";

        var target = _currentTarget;
        if (target != null && target.Type == ObjectType.Monster && !target.Dead)
            return $"I'm killing {target.Name} at {map}";
        var nudgePoint = _nudgePoint;   // copies: the AI thread may change these while we read
        var nudgeMap = _nudgeMap;
        if (nudgeMap != null && GameClock.UtcNow < _nudgeUntil)
        {
            if (nudgePoint.HasValue)
                return $"I'm heading to {nudgePoint.Value.X},{nudgePoint.Value.Y} on {nudgeMap} (currently at {map})";
            return $"I'm exploring {nudgeMap}, at {map}";
        }
        return $"I'm finding something to kill at {map}";
    }

    /// <summary>Handles a single chat line; returns true if it was a conversational message.</summary>
    private bool TryHandleChatter(string sender, string message)
    {
        string text = NormalizeChat(message);
        if (text.Length == 0) return false;

        if (WhereAreYouPhrases.Contains(text))
        {
            string map = CurrentMapTitle();
            _ = Client.SendWhisperAsync(sender, Random.Next(2) == 0 ? $"I am at {map}" : map);
            return true;
        }
        if (WhatDoingPhrases.Contains(text))
        {
            _ = Client.SendWhisperAsync(sender, DescribeActivity());
            return true;
        }

        if (text.StartsWith("you should") || text.StartsWith("go and") || text.StartsWith("try and") ||
            text.StartsWith("why dont you") || text.StartsWith("head to") || text.StartsWith("go to") ||
            text.StartsWith("travel to") || text.StartsWith("hunt in") || text.StartsWith("please go"))
        {
            // a map file name anywhere in the message, e.g. "hunt in OmaCave(D001)"
            var tokens = message.Split(new[] { ' ', '(', ')', ',', '.', '!', '?', '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            var numbers = tokens.Where(t => int.TryParse(t, out _)).Select(int.Parse).ToList();
            Point? cell = numbers.Count >= 2 ? new Point(numbers[0], numbers[1]) : null;

            var mapTokens = tokens.Where(t => t.Length >= 2 && t.Length <= 40 &&
                    File.Exists(Path.Combine(MapManager.MapDirectory, t + ".map")))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string? mapToken = mapTokens.FirstOrDefault();
            string currentMapName = Path.GetFileNameWithoutExtension(Client.CurrentMapFile) ?? string.Empty;

            bool KnownRoute(string m) =>
                string.Equals(m, currentMapName, StringComparison.OrdinalIgnoreCase) ||
                MovementHelper.FindTravelPath(Client, Path.Combine(MapManager.MapDirectory, m + ".map")) != null;

            if (mapToken != null)
            {
                if (!KnownRoute(mapToken))
                {
                    if (cell.HasValue)
                    {
                        // No route to the target map. The cell is a door: on the second map named
                        // in the message ("... D001 ... at n0 152 41"), or else on this map.
                        string doorMap = mapTokens.Count >= 2 ? mapTokens[1] : currentMapName;
                        if (!KnownRoute(doorMap))
                        {
                            _ = Client.SendWhisperAsync(sender, "I'm not sure where that is");
                            return true;
                        }
                        EnqueueNudge($"goto {doorMap} {cell.Value.X} {cell.Value.Y}", doorCell: true);
                        _ = Client.SendWhisperAsync(sender, $"ok, heading to {cell.Value.X},{cell.Value.Y} on {doorMap}");
                    }
                    else
                    {
                        _ = Client.SendWhisperAsync(sender, "I'm not sure where that is");
                    }
                    return true;
                }
                EnqueueNudge(cell.HasValue ? $"goto {mapToken} {cell.Value.X} {cell.Value.Y}" : $"goto {mapToken}");
                _ = Client.SendWhisperAsync(sender, $"ok, heading to {mapToken}");
                return true;
            }

            if (cell.HasValue)
            {
                EnqueueNudge($"goto {cell.Value.X} {cell.Value.Y}");
                _ = Client.SendWhisperAsync(sender, $"ok, heading to {cell.Value.X},{cell.Value.Y}");
                return true;
            }

            if (text.Contains("another map") || text.Contains("different map") || text.Contains("new map") ||
                text.Contains("somewhere else") || text.Contains("other map"))
            {
                _forceExplore = true;
                _nextBestMapCheck = GameClock.UtcNow;
                _ = Client.SendWhisperAsync(sender, "ok, I'll look for another map");
                return true;
            }
        }
        return false;
    }

    private bool _forceExplore;

    private void OnWhisperReceived(string sender, string message)
    {
        if (TryHandleChatter(sender, message)) return;

        if (Client.Travelling && (_travelDestinationMap != null || Client.CurrentNpcInteraction != NpcInteractionType.General))
            return;

        if (message.Equals("group?", StringComparison.OrdinalIgnoreCase))
        {
            if (!Client.IsGrouped && Client.AllowGroup && Client.GroupMembers.Count < Client.Personality.MaxGroupCount)
                _ = Client.SendWhisperAsync(sender, "yes");
        }
        else if (message.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            if (_groupRequestTimes.TryGetValue(sender, out var time) &&
                GameClock.UtcNow - time < TimeSpan.FromMinutes(10) &&
                Client.AllowGroup && Client.GroupMembers.Count < Client.Personality.MaxGroupCount &&
                (Client.GroupMembers.Count == 0 || Client.IsGroupLeader))
            {
                _ = Client.InviteToGroupAsync(sender);
            }
        }
        else if (message.Equals("groupleader", StringComparison.OrdinalIgnoreCase))
        {
            var leader = Client.GroupLeader ?? "no leader";
            _ = Client.SendWhisperAsync(sender, leader);
        }
    }

    private void TriggerInventoryRefresh()
    {
        if (_refreshInventory) return;
        _refreshInventory = true;
        _inventoryTeleportTask = UseInventoryTownTeleportAsync();
    }

    private async Task HandleGroupingAsync()
    {
        if (Client.Travelling && (_travelDestinationMap != null || Client.CurrentNpcInteraction != NpcInteractionType.General))
            return;

        foreach (var kv in _groupRequestTimes.ToList())
            if (GameClock.UtcNow - kv.Value >= TimeSpan.FromMinutes(10))
                _groupRequestTimes.Remove(kv.Key);

        if (!Client.AllowGroup) return;
        if (Client.GroupMembers.Count >= Client.Personality.MaxGroupCount) return;
        if (Client.IsGrouped && !Client.IsGroupLeader) return;

        foreach (var player in Client.TrackedObjects.Values.Where(o => o.Type == ObjectType.Player && o.Id != Client.ObjectId))
        {
            if (Client.GroupMembers.Contains(player.Name)) continue;
            if (_groupRequestTimes.TryGetValue(player.Name, out var t) && GameClock.UtcNow - t < TimeSpan.FromMinutes(10))
                continue;

            bool killing = Client.TrackedObjects.Values.Any(m => m.Type == ObjectType.Monster &&
                m.EngagedWith == player.Id && GameClock.UtcNow - m.LastEngagedTime < TimeSpan.FromSeconds(5));
            if (!killing) continue;

            await Client.SendWhisperAsync(player.Name, "group?");
            _groupRequestTimes[player.Name] = GameClock.UtcNow;
        }
    }

    private async Task UseInventoryTownTeleportAsync()
    {
        if (GameClock.UtcNow < _nextInventoryTeleportTime) return;
        Client.LeaveGroup();
        var teleport = Client.FindTownTeleport();
        if (teleport == null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var mapChange = Client.WaitForMapChangeAsync(waitForNextMap: true, cts.Token);
        await Client.UseItemAsync(teleport);
        string name = teleport.Info?.FriendlyName ?? "town teleport";
        Client.Log($"Used {name} for inventory refresh");
        if (mapChange.IsCompleted)
            mapChange = Client.WaitForMapChangeAsync(waitForNextMap: true, cts.Token);
        try
        {
            await mapChange;
            await GameClock.Delay(TimeSpan.FromSeconds(3));
            await Client.RecordSafezoneAsync();
            _nextInventoryTeleportTime = GameClock.UtcNow + TimeSpan.FromMinutes(10);
            _nextTownTeleportTime = GameClock.UtcNow + TimeSpan.FromMinutes(1);
        }
        catch (TaskCanceledException)
        {
            Client.Log($"Map did not change after using {name}");
            _nextInventoryTeleportTime = GameClock.UtcNow + TimeSpan.FromMinutes(1);
            _nextTownTeleportTime = GameClock.UtcNow + TimeSpan.FromMinutes(1);
        }
    }

    private async Task WaitForInventoryTeleportAsync()
    {
        if (_inventoryTeleportTask == null) return;
        try
        {
            await _inventoryTeleportTask;
        }
        finally
        {
            _inventoryTeleportTask = null;
        }
    }

    protected virtual int WalkDelay => 600;
    protected virtual int AttackDelay => Client.GetAttackDelay();
    protected virtual TimeSpan RoamPathFindInterval => TimeSpan.FromSeconds(2);
    protected virtual TimeSpan FailedPathFindDelay => TimeSpan.FromSeconds(5);
    protected virtual TimeSpan TravelPathFindInterval => TimeSpan.FromSeconds(1);
    protected virtual TimeSpan FailedTravelPathFindDelay => TimeSpan.FromSeconds(1);
    protected virtual TimeSpan EquipCheckInterval => TimeSpan.FromSeconds(5);
    protected virtual int GoodsResolveDistance => 100;
    protected virtual double HpPotionWeightFraction => 0;
    protected virtual double MpPotionWeightFraction => 0;
    protected virtual Stat[] OffensiveStats => Array.Empty<Stat>();
    protected virtual Stat[] DefensiveStats => Array.Empty<Stat>();

    private bool _needsMpPotions;
    private bool _needsMountFood;
    private IReadOnlyList<DesiredItem>? _baseDesiredItems;
    protected virtual IReadOnlyList<DesiredItem> DesiredItems
    {
        get
        {
            bool needsMp = Client.HasSpellsThatRequireMP();
            bool needsFood = Client.MountNeedsFood();
            if (_baseDesiredItems == null || needsMp != _needsMpPotions || needsFood != _needsMountFood)
            {
                _needsMpPotions = needsMp;
                _needsMountFood = needsFood;
                _baseDesiredItems = BuildDesiredItems(needsMp, needsFood);
            }
            return _baseDesiredItems;
        }
    }

    private IReadOnlyList<DesiredItem> BuildDesiredItems(bool needsMpPotions, bool needsMountFood)
    {
        double hpWeight = HpPotionWeightFraction;
        if (!needsMpPotions)
            hpWeight += MpPotionWeightFraction;

        var list = new List<DesiredItem>
        {
            new DesiredItem(ItemType.Potion, hpPotion: true, weightFraction: hpWeight)
        };

        if (needsMpPotions)
            list.Add(new DesiredItem(ItemType.Potion, hpPotion: false, weightFraction: MpPotionWeightFraction));

        list.Add(new DesiredItem(ItemType.Torch, count: 1));
        list.Add(new DesiredItem(ItemType.Scroll, shape: 1, count: 1));
        list.Add(new DesiredItem(ItemType.Scroll, shape: 2, count: RandomTeleportStock));
        if (needsMountFood)
            list.Add(new DesiredItem(ItemType.Food, count: 1));

        return list.ToArray();
    }
    private DateTime _nextEquipCheck = GameClock.UtcNow;
    private DateTime _nextAttackTime = GameClock.UtcNow;
    private DateTime _nextPotionTime = DateTime.MinValue;
    private DateTime _nextTownTeleportTime = DateTime.MinValue;
    private DateTime _nextInventoryTeleportTime = DateTime.MinValue;
    private DateTime _nextBestMapCheck = DateTime.MinValue;
    private string? _currentBestMap;
    private DateTime _travelPauseUntil = DateTime.MinValue;
    private List<MapMovementEntry>? _travelPath;
    private int _travelIndex;
    private string? _travelDestinationMap;
    private DateTime _stationarySince = DateTime.MinValue;
    private Point _lastStationaryLocation = Point.Empty;
    private DateTime _travelStuckSince = DateTime.MinValue;
    private DateTime _lastMoveOrAttackTime = DateTime.MinValue;
    private DateTime _movementSaveSince = DateTime.MinValue;
    
    private readonly Dictionary<(Point Location, string Name), RetryInfo> _itemRetryTimes = new();
    private readonly Dictionary<uint, DateTime> _monsterIgnoreTimes = new();
    private static readonly TimeSpan ItemRetryDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan UnreachableItemRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DroppedItemRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MonsterIgnoreDelay = TimeSpan.FromSeconds(10);
    private const int DangerousMonsterRange = 3;
    private bool _sentRevive;
    private bool _sellingItems;
    private bool _repairingItems;
    private bool _buyingItems;
    private bool _buyAttempted;
    private bool _refreshInventory;
    private Task? _inventoryTeleportTask;
    private HashSet<ItemType> _pendingBuyTypes = new();

    private class RetryInfo
    {
        public DateTime RetryAt;
        public TimeSpan Delay;
        public bool LinearIncrease;

        public RetryInfo(TimeSpan delay, bool linearIncrease)
        {
            Delay = delay;
            LinearIncrease = linearIncrease;
            RetryAt = GameClock.UtcNow + delay;
        }
    }

    protected void IgnoreMonster(uint id, TimeSpan? duration = null)
    {
        _monsterIgnoreTimes[id] = GameClock.UtcNow + (duration ?? MonsterIgnoreDelay);
        if (_currentTarget?.Id == id)
        {
            _currentTarget = null;
            _nextTargetSwitchTime = DateTime.MinValue;
        }
    }

    private void IgnoreItem(Point location, string name, TimeSpan baseDelay, bool linearIncrease = false)
    {
        var key = (location, name);
        if (_itemRetryTimes.TryGetValue(key, out var info))
        {
            if (linearIncrease)
            {
                if (!info.LinearIncrease || info.Delay < baseDelay)
                {
                    info.Delay = baseDelay;
                }
                else
                {
                    info.Delay += TimeSpan.FromSeconds(1);
                }
                info.LinearIncrease = true;
            }
            else
            {
                // doubling forever overflows DateTime and killed the agent: cap at an hour
                var newDelayTicks = Math.Min(TimeSpan.FromHours(1).Ticks, Math.Max(info.Delay.Ticks * 2, baseDelay.Ticks));
                info.Delay = TimeSpan.FromTicks(newDelayTicks);
                info.LinearIncrease = false;
            }
            info.RetryAt = GameClock.UtcNow + info.Delay;
        }
        else
        {
            _itemRetryTimes[key] = new RetryInfo(baseDelay, linearIncrease);
        }
    }

    protected virtual int GetItemScore(UserItem item, EquipmentSlot slot)
    {
        if (item.Info == null) return 0;

        var stats = IsOffensiveSlot(slot) ? OffensiveStats : DefensiveStats;
        if (stats.Length == 0)
        {
            int score = item.Info.Stats.Count;
            if (item.AddedStats != null)
                score += item.AddedStats.Count;
            return score;
        }

        int total = 0;
        foreach (var s in stats)
            total += item.Info.Stats[s] + item.AddedStats[s];
        return total;
    }

    private Point GetRandomPoint(PlayerAgents.Map.MapData map, Random random, Point origin, int radius, MirDirection? preferred)
    {
        if (preferred == null)
            return MovementHelper.GetRandomPoint(Client, map, random, origin, radius);

        const int attempts = 20;
        var obstacles = MovementHelper.BuildObstacles(Client);

        for (int i = 0; i < attempts; i++)
        {
            var dir = Functions.ShiftDirection(preferred.Value, random.Next(-1, 2));
            int distance = random.Next(1, radius + 1);
            var candidate = Functions.PointMove(origin, dir, distance);

            if (map.IsWalkable(candidate.X, candidate.Y) && !obstacles.Contains(candidate))
                return candidate;
        }

        return MovementHelper.GetRandomPoint(Client, map, random, origin, radius);
    }

    private UserItem? GetBestItemForSlot(EquipmentSlot slot, IEnumerable<UserItem?> inventory, UserItem? current)
    {
        int bestScore = current != null ? GetItemScore(current, slot) : -1;
        UserItem? bestItem = current;
        foreach (var item in inventory)
        {
            if (item == null) continue;
            if (!Client.CanEquipItem(item, slot)) continue;
            int score = GetItemScore(item, slot);
            if (bestItem == null || score > bestScore)
            {
                bestItem = item;
                bestScore = score;
            }
        }
        return bestItem;
    }

    private UserItem? GetBestMountItemForSlot(MountSlot slot, IEnumerable<UserItem?> inventory, UserItem? current)
    {
        int bestScore = current != null ? GetItemScore(current, EquipmentSlot.Mount) : -1;
        UserItem? bestItem = current;
        foreach (var item in inventory)
        {
            if (item == null) continue;
            if (!Client.CanEquipMountItem(item, slot)) continue;
            int score = GetItemScore(item, EquipmentSlot.Mount);
            if (bestItem == null || score > bestScore)
            {
                bestItem = item;
                bestScore = score;
            }
        }
        return bestItem;
    }

    private async Task CheckEquipmentAsync()
    {
        var inventory = Client.Inventory;
        var equipment = Client.Equipment;
        if (inventory == null || equipment == null) return;

        // create a mutable copy so we can mark equipped items as used
        var available = inventory.ToList();

        for (int slot = 0; slot < equipment.Count; slot++)
        {
            var equipSlot = (EquipmentSlot)slot;
            if (equipSlot == EquipmentSlot.Torch) continue;
            UserItem? current = equipment[slot];
            UserItem? bestItem = GetBestItemForSlot(equipSlot, available, current);

            if (bestItem != null && bestItem != current)
            {
                await Client.EquipItemAsync(bestItem, equipSlot);
                int idx = available.IndexOf(bestItem);
                if (idx >= 0) available[idx] = null; // prevent using same item twice
                if (bestItem.Info != null)
                    Client.Log($"I have equipped {bestItem.Info.FriendlyName}");
            }
        }

        var mount = equipment.Count > (int)EquipmentSlot.Mount ? equipment[(int)EquipmentSlot.Mount] : null;
        if (mount != null)
        {
            for (int slot = 0; slot < mount.Slots.Length; slot++)
            {
                var mountSlot = (MountSlot)slot;
                UserItem? current = mount.Slots[slot];
                UserItem? bestItem = GetBestMountItemForSlot(mountSlot, available, current);
                if (bestItem != null && bestItem != current)
                {
                    await Client.EquipMountItemAsync(bestItem, mountSlot);
                    int idx = available.IndexOf(bestItem);
                    if (idx >= 0) available[idx] = null;
                    if (bestItem.Info != null)
                        Client.Log($"I have equipped {bestItem.Info.FriendlyName}");
                }
            }
        }

        // handle torch based on time of day
        var torchSlot = EquipmentSlot.Torch;
        UserItem? currentTorch = equipment.Count > (int)torchSlot ? equipment[(int)torchSlot] : null;
        bool dark = Client.TimeOfDay == LightSetting.Night ||
                    Client.MapLight == LightSetting.Night ||
                    Client.MapDarkLight > 0;

        if (dark)
        {
            UserItem? bestTorch = GetBestItemForSlot(torchSlot, available, currentTorch);
            if (bestTorch != null && bestTorch != currentTorch)
            {
                await Client.EquipItemAsync(bestTorch, torchSlot);
                int idx = available.IndexOf(bestTorch);
                if (idx >= 0) available[idx] = null;
                if (bestTorch.Info != null)
                    Client.Log($"I have equipped {bestTorch.Info.FriendlyName}");
            }
        }
        else if (!dark && currentTorch != null)
        {
            if (currentTorch.Info != null)
                Client.Log($"I have unequipped {currentTorch.Info.FriendlyName}");
            await Client.UnequipItemAsync(torchSlot);
        }

        await Client.UseLearnableBooksAsync();
    }

    private async Task TryUsePotionsAsync()
    {
        if (GameClock.UtcNow < _nextPotionTime) return;

        int maxHP = Client.GetMaxHP();
        int maxMP = Client.GetMaxMP();

        var target = _currentTarget;

        if (target != null && target.Type == ObjectType.Monster)
        {
            int dmg = Client.MonsterMemory.GetDamage(target.Name);
            if (dmg > 0 && Client.HP <= dmg)
            {
                var pot = Client.FindPotion(true);
                if (pot != null)
                {
                    await Client.UseItemAsync(pot);
                    string name = pot.Info?.FriendlyName ?? "HP potion";
                    Client.Log($"Used {name}");
                    _nextPotionTime = GameClock.UtcNow + TimeSpan.FromSeconds(1);
                    return;
                }
            }
        }

        if (Client.HP < maxHP)
        {
            var pot = Client.FindPotion(true);
            double hpPercent = (double)Client.HP / maxHP;
            if (pot != null)
            {
                int heal = Client.GetPotionRestoreAmount(pot, true);
                if (heal > 0 && (maxHP - Client.HP >= heal || hpPercent <= 0.15))
                {
                    await Client.UseItemAsync(pot);
                    string name = pot.Info?.FriendlyName ?? "HP potion";
                    Client.Log($"Used {name}");
                    _nextPotionTime = GameClock.UtcNow + TimeSpan.FromSeconds(1);
                    return;
                }
            }
            else if (GameClock.UtcNow >= _nextTownTeleportTime && hpPercent <= 0.15)
            {
                var teleport = Client.FindTownTeleport();
                if (teleport != null)
                {
                    var mapChange = Client.WaitForMapChangeAsync(waitForNextMap: true);
                    await Client.UseItemAsync(teleport);
                    string name = teleport.Info?.FriendlyName ?? "town teleport";
                    Client.Log($"Used {name}");
                    await mapChange;
                    await Client.RecordSafezoneAsync();
                    _nextPotionTime = GameClock.UtcNow + TimeSpan.FromSeconds(1);
                    _nextTownTeleportTime = GameClock.UtcNow + TimeSpan.FromMinutes(1);
                    TriggerInventoryRefresh();
                    return;
                }
                else
                {
                    TriggerInventoryRefresh();
                }
            }
        }

        if (Client.MP < maxMP)
        {
            var pot = Client.FindPotion(false);
            if (pot != null)
            {
                int heal = Client.GetPotionRestoreAmount(pot, false);
                double mpPercent = (double)Client.MP / maxMP;
                if (heal > 0 && (maxMP - Client.MP >= heal || mpPercent <= 0.15))
                {
                    await Client.UseItemAsync(pot);
                    string name = pot.Info?.FriendlyName ?? "MP potion";
                    Client.Log($"Used {name}");
                    _nextPotionTime = GameClock.UtcNow + TimeSpan.FromSeconds(1);
                }
            }
            else
            {
                int minCost = GetMinAttackSpellCost();
                if (minCost > 0 && Client.MP < minCost)
                    TriggerInventoryRefresh();
            }
        }
    }

    private async Task TryFeedMountAsync()
    {
        if (!Client.MountNeedsFood()) return;

        var food = Client.FindMountFood();
        if (food != null)
        {
            await Client.UseItemAsync(food);
            string name = food.Info?.FriendlyName ?? "mount food";
            Client.Log($"Fed mount with {name}");
            return;
        }

        UpdatePendingBuyTypes();
    }

    private TrackedObject? FindClosestTarget(Point current, out int bestDist)
    {
        // if we are standing on an item, try to pick it up before doing anything else
        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type == ObjectType.Item && obj.Location == current &&
                (!_itemRetryTimes.TryGetValue((obj.Location, obj.Name), out var retry) || GameClock.UtcNow >= retry.RetryAt) &&
                Client.HasFreeBagSpace() && Client.GetCurrentBagWeight() < Client.GetMaxBagWeight())
            {
                bestDist = 0;
                return obj;
            }
        }

        TrackedObject? closestMonster = null;
        int monsterDist = int.MaxValue;
        TrackedObject? groupMonster = null;
        int groupDist = int.MaxValue;
        TrackedObject? closestItem = null;
        int itemDist = int.MaxValue;

        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type == ObjectType.Monster)
            {
                if (_monsterIgnoreTimes.TryGetValue(obj.Id, out var ignore) && GameClock.UtcNow < ignore)
                    continue;
                if (obj.Dead || obj.Hidden) continue;
                if (obj.Tamed) continue;
                if (string.IsNullOrEmpty(obj.Name)) continue;
                if (IsDangerousMonster(obj)) continue;
                if (ShouldIgnoreMonster(obj)) continue;
                if (IgnoredAIs.Contains(obj.AI)) continue;
                if (IsUnproductiveMonster(obj)) continue;
                int dist = Functions.MaxDistance(current, obj.Location);
                if (obj.EngagedWith.HasValue && obj.EngagedWith.Value != Client.ObjectId)
                {
                    if (Client.IsGrouped && Client.IsGroupMember(obj.EngagedWith.Value))
                    {
                        if (dist < groupDist)
                        {
                            groupDist = dist;
                            groupMonster = obj;
                        }
                    }
                    continue;
                }
                if (dist < monsterDist)
                {
                    monsterDist = dist;
                    closestMonster = obj;
                }
            }
            else if (obj.Type == ObjectType.Item)
            {
                if (_itemRetryTimes.TryGetValue((obj.Location, obj.Name), out var retry) && GameClock.UtcNow < retry.RetryAt)
                    continue;
                int dist = Functions.MaxDistance(current, obj.Location);
                if (dist < itemDist)
                {
                    itemDist = dist;
                    closestItem = obj;
                }
            }
        }

        if (groupMonster != null)
        {
            bestDist = groupDist;
            return groupMonster;
        }

        // Prioritize adjacent monsters
        if (closestMonster != null && monsterDist <= 1)
        {
            bestDist = monsterDist;
            return closestMonster;
        }

        // choose nearest between remaining options
        if (closestMonster != null && (closestItem == null || monsterDist <= itemDist))
        {
            bestDist = monsterDist;
            return closestMonster;
        }

        if (closestItem != null)
        {
            bool isGold = string.Equals(closestItem.Name, "Gold", StringComparison.OrdinalIgnoreCase);
            if (isGold || (Client.HasFreeBagSpace() && Client.GetCurrentBagWeight() < Client.GetMaxBagWeight()))
            {
                bestDist = itemDist;
                return closestItem;
            }
        }

        bestDist = int.MaxValue;
        return null;
    }

    private async Task<List<Point>> FindPathAsync(PlayerAgents.Map.MapData map, Point start, Point dest, uint ignoreId = 0, int radius = 1)
    {
        return await MovementHelper.FindPathAsync(Client, map, start, dest, ignoreId, radius);
    }

    private async Task<bool> MoveAlongPathAsync(List<Point> path, Point destination)
    {
        bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, destination);
        Client.CurrentPathPoints = path.ToList();
        if (moved)
            _lastMoveOrAttackTime = GameClock.UtcNow;
        return moved;
    }

    protected virtual async Task<bool> MoveToTargetAsync(PlayerAgents.Map.MapData map, Point current, TrackedObject target, int radius = 1)
    {
        int distance = Functions.MaxDistance(current, target.Location);

        if (target.Type == ObjectType.Item)
        {
            if (distance > 0)
            {
                var path = await FindPathAsync(map, current, target.Location, target.Id, 0);
                bool moved = path.Count > 0 && await MoveAlongPathAsync(path, target.Location);
                if (!moved)
                {
                    bool blocked = Client.TrackedObjects.Values.Any(o =>
                        !o.Dead &&
                        (o.Type == ObjectType.Player || o.Type == ObjectType.Monster) &&
                        o.Location == target.Location);
                    var delay = path.Count == 0 || blocked ? UnreachableItemRetryDelay : ItemRetryDelay;
                    IgnoreItem(target.Location, target.Name, delay, linearIncrease: true);
                    _currentTarget = null;
                }
                return true;
            }

            return false;
        }

        if (ShouldIgnoreDistantTarget(target, distance))
        {
            IgnoreMonster(target.Id);
            return true;
        }

        if (distance > radius)
        {
            var path = await FindPathAsync(map, current, target.Location, target.Id, radius);
            bool moved = path.Count > 0 && await MoveAlongPathAsync(path, target.Location);
            if (!moved)
            {
                IgnoreMonster(target.Id);
            }
            return true;
        }

        return false;
    }

    private async Task<(List<Point> Path, int PathSteps, int StepsOutsideRadius)> FindGroupPathAsync(PlayerAgents.Map.MapData map, Point start, TrackedObject target, int radius)
    {
        uint ignoreId = radius > 0 ? 0u : target.Id;
        var path = await FindPathAsync(map, start, target.Location, ignoreId, radius);
        if (path.Count == 0)
            return (path, int.MaxValue, int.MaxValue);

        int pathSteps = Math.Max(path.Count - 1, 0);
        int stepsOutsideRadius;

        if (radius > 0)
        {
            stepsOutsideRadius = pathSteps;
            for (int i = 0; i < path.Count; i++)
            {
                if (Functions.MaxDistance(path[i], target.Location) <= radius)
                {
                    stepsOutsideRadius = i;
                    break;
                }
            }
        }
        else
        {
            stepsOutsideRadius = pathSteps;
        }

        return (path, pathSteps, stepsOutsideRadius);
    }

    private static List<Point> TrimPathBySteps(List<Point> path, int stepsToTake)
    {
        if (path.Count == 0 || stepsToTake <= 0)
            return new List<Point>();

        int lastIndex = Math.Min(stepsToTake, path.Count - 1);
        return path.GetRange(0, lastIndex + 1);
    }

    private bool IsGroupInCombat()
    {
        var currentTarget = _currentTarget;
        if (currentTarget != null && currentTarget.Type == ObjectType.Monster && !currentTarget.Dead)
            return true;

        var now = GameClock.UtcNow;
        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type != ObjectType.Monster || obj.Dead || obj.Hidden) continue;
            if (!obj.EngagedWith.HasValue) continue;
            if (now - obj.LastEngagedTime > GroupCombatGracePeriod) continue;

            if (obj.EngagedWith.Value == Client.ObjectId)
                return true;
            if (Client.IsGrouped && Client.IsGroupMember(obj.EngagedWith.Value))
                return true;
        }

        return false;
    }

    private async Task<bool> TryMaintainGroupSpacingAsync(PlayerAgents.Map.MapData map, Point current)
    {
        const int followerFollowRadius = 3;
        const int followerCombatRadius = 9;
        const int leaderRadius = 9;

        int followerRadius = IsGroupInCombat() ? followerCombatRadius : followerFollowRadius;

        if (Client.GroupLeader != null && !Client.IsGroupLeader)
        {
            var leaderName = Client.GroupLeader;
            var leader = Client.TrackedObjects.Values
                .Where(o => o.Type == ObjectType.Player && o.Name.Equals(leaderName, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();

            if (leader == null)
            {
                _lastLeaderPathSteps = null;
                return false;
            }

            var (path, pathSteps, stepsOutsideRadius) = await FindGroupPathAsync(map, current, leader, followerRadius);
            if (path.Count == 0 || pathSteps == int.MaxValue)
            {
                if (_lastLeaderPathSteps != int.MaxValue)
                {
                    Client.Log($"Unable to find path to group leader {leader.Name}; treating as out of range (radius {followerRadius}).");
                    _lastLeaderPathSteps = int.MaxValue;
                }
                await GameClock.Delay(WalkDelay);
                return true;
            }

            if (stepsOutsideRadius > 0)
            {
                if (_lastLeaderPathSteps != pathSteps)
                {
                    Client.Log($"Group leader {leader.Name} is {pathSteps} steps away (allowed radius {followerRadius}), following path.");
                    _lastLeaderPathSteps = pathSteps;
                }

                var followPath = TrimPathBySteps(path, stepsOutsideRadius);
                if (followPath.Count > 1)
                {
                    bool moved = await MoveAlongPathAsync(followPath, followPath[followPath.Count - 1]);
                    if (!moved)
                    {
                        Client.Log($"Failed to move along path toward group leader {leader.Name}.");
                    }
                }
                await GameClock.Delay(WalkDelay);
                return true;
            }

            if (_lastLeaderPathSteps.HasValue)
                _lastLeaderPathSteps = null;

            return false;
        }

        if (Client.IsGroupLeader)
        {
            TrackedObject? farMember = null;
            List<Point>? regroupPath = null;
            string? farMemberName = null;
            int farDistance = leaderRadius;

            foreach (var name in Client.GroupMembers)
            {
                if (string.Equals(name, Client.PlayerName, StringComparison.OrdinalIgnoreCase)) continue;

                if (_memberRegroupRetryTimes.TryGetValue(name, out var retryAt))
                {
                    if (GameClock.UtcNow < retryAt)
                        continue;
                    _memberRegroupRetryTimes.Remove(name);
                }

                var member = Client.TrackedObjects.Values
                    .Where(o => o.Type == ObjectType.Player && o.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();

                if (member == null)
                {
                    _memberPathStepCounts.Remove(name);
                    _memberRegroupFailureCounts.Remove(name);
                    _memberRegroupRetryTimes.Remove(name);
                    continue;
                }

                var key = member.Name;
                int distance = Functions.MaxDistance(current, member.Location);

                if (distance > leaderRadius)
                {
                    var (path, pathSteps, stepsOutsideRadius) = await FindGroupPathAsync(map, current, member, leaderRadius);
                    if (path.Count == 0 || pathSteps == int.MaxValue)
                    {
                        if (!_memberPathStepCounts.TryGetValue(key, out var recorded) || recorded != int.MaxValue)
                        {
                            Client.Log($"Unable to find path to group member {key}; they are out of range (radius {leaderRadius}).");
                            _memberPathStepCounts[key] = int.MaxValue;
                        }
                        _memberRegroupFailureCounts.Remove(key);
                        _memberRegroupRetryTimes.Remove(key);
                        continue;
                    }

                    if (stepsOutsideRadius > 0)
                    {
                        if (!_memberPathStepCounts.TryGetValue(key, out var recorded) || recorded != distance)
                        {
                            Client.Log($"Group member {key} is {distance} cells away (allowed radius {leaderRadius}).");
                            _memberPathStepCounts[key] = distance;
                        }

                        if (distance > farDistance)
                        {
                            farDistance = distance;
                            farMember = member;
                            farMemberName = key;
                            regroupPath = TrimPathBySteps(path, stepsOutsideRadius);
                        }
                    }
                    else
                    {
                        if (_memberPathStepCounts.ContainsKey(key))
                            _memberPathStepCounts.Remove(key);
                        _memberRegroupFailureCounts.Remove(key);
                        _memberRegroupRetryTimes.Remove(key);
                    }
                }
                else
                {
                    if (_memberPathStepCounts.ContainsKey(key))
                        _memberPathStepCounts.Remove(key);
                    _memberRegroupFailureCounts.Remove(key);
                    _memberRegroupRetryTimes.Remove(key);
                }
            }

            var allowed = new HashSet<string>(Client.GroupMembers, StringComparer.OrdinalIgnoreCase);
            foreach (var key in _memberPathStepCounts.Keys.Where(name => !allowed.Contains(name)).ToList())
                _memberPathStepCounts.Remove(key);
            foreach (var key in _memberRegroupFailureCounts.Keys.Where(name => !allowed.Contains(name)).ToList())
                _memberRegroupFailureCounts.Remove(key);
            foreach (var key in _memberRegroupRetryTimes.Keys.Where(name => !allowed.Contains(name)).ToList())
                _memberRegroupRetryTimes.Remove(key);

            if (farMember != null && regroupPath != null)
            {
                var key = farMemberName ?? farMember.Name;
                bool moved = regroupPath.Count > 1 && await MoveAlongPathAsync(regroupPath, regroupPath[regroupPath.Count - 1]);
                if (moved)
                {
                    _memberRegroupFailureCounts.Remove(key);
                    _memberRegroupRetryTimes.Remove(key);
                    await GameClock.Delay(WalkDelay);
                    return true;
                }

                int failures = _memberRegroupFailureCounts.TryGetValue(key, out var recordedFailure)
                    ? recordedFailure + 1
                    : 1;
                _memberRegroupFailureCounts[key] = failures;
                int capped = Math.Clamp(failures, 1, 5);
                var retryDelay = TimeSpan.FromMilliseconds(WalkDelay * capped);
                _memberRegroupRetryTimes[key] = GameClock.UtcNow + retryDelay;
                Client.Log($"Failed to move toward group member {farMember.Name} while regrouping (attempt {failures}); retrying in {retryDelay.TotalSeconds:0.##}s.");
                return false;
            }
        }

        return false;
    }

    protected virtual async Task AttackTargetAsync(TrackedObject target, Point current)
    {
        if (target.Type == ObjectType.Item)
        {
            if (Client.HasFreeBagSpace() && Client.GetCurrentBagWeight() < Client.GetMaxBagWeight())
            {
                await Client.PickUpAsync();
            }
            IgnoreItem(target.Location, target.Name, ItemRetryDelay);
            _currentTarget = null;
            return;
        }

        if (target.Dead || target.Hidden)
        {
            _currentTarget = null;
            return;
        }

        if (GameClock.UtcNow >= _nextAttackTime)
        {
            if (Client.RidingMount)
            {
                await Client.EnsureUnmountedAsync();
            }

            await AttackMonsterAsync(target, current);
        }
    }

    protected virtual bool ShouldIgnoreDistantTarget(TrackedObject target, int distance)
    {
        return distance > 20;
    }

    protected virtual bool ShouldIgnoreMonster(TrackedObject monster)
    {
        return false;
    }

    protected virtual Task<bool> OnBeginTravelToBestMapAsync()
    {
        return Task.FromResult(true);
    }

    protected virtual void OnTameCommand()
    {
    }

    protected virtual string GetMonsterTargetAction(TrackedObject monster)
    {
        return $"attacking {monster.Name}";
    }

    protected void SetBestMap(string? map)
    {
        _currentBestMap = map;
    }

    /// <summary>
    /// Learned from shared skill stats: this class has swung at this monster many times and almost never hit
    /// (e.g. very high agility). Not worth chasing unless it is already attacking us.
    /// </summary>
    private bool IsUnproductiveMonster(TrackedObject monster)
    {
        // Tree AI (3): server only lets plain melee-type hits through (1 damage each); spells and arrows do nothing.
        const byte TreeAI = 3;
        if (monster.AI == TreeAI && Client.PlayerClass is MirClass.Wizard or MirClass.Taoist or MirClass.Archer)
            return true;
        if (monster.EngagedWith.HasValue && monster.EngagedWith.Value == Client.ObjectId)
            return false;
        var bank = Client.SkillStats;
        var cls = Client.PlayerClass;
        if (bank == null || cls == null || string.IsNullOrEmpty(monster.Name))
            return false;
        var score = bank.Query(cls.Value, Spell.None, monster.Name, Client.Level);
        return score.FromMonster && score.Uses >= 80 && score.HitRate < 0.12;
    }

    private bool IsDangerousMonster(TrackedObject monster)
    {
        if (monster.Tamed)
            return false;
        if (IgnoredAIs.Contains(monster.AI))
            return false;
        // Already being attacked by it: running away just gives free hits (and the avoid logic used to leave
        // bots standing still while it hit them). Fight back unless nearly dead.
        if (monster.EngagedWith.HasValue && monster.EngagedWith.Value == Client.ObjectId && HpPercent >= 35)
            return false;
        // Right next to us and healthy: backing off only hands it free hits.
        if (!monster.Dead && HpPercent >= 50 &&
            Functions.MaxDistance(Client.CurrentLocation, monster.Location) <= 1 &&
            !(monster.EngagedWith.HasValue && monster.EngagedWith.Value != Client.ObjectId))
            return false;

        int dmg = Client.MonsterMemory.GetDamage(monster.Name);
        int maxHP = Client.GetMaxHP();
        double deaths = Client.MonsterDeathScore(monster.Name);

        // What this class has actually experienced: how often it fights the monster (a fight is roughly 8
        // attacks) versus how often agents die to it. This beats the worst single hit ever seen, which ignores
        // armour, agility and how fast we kill it.
        var bank = Client.SkillStats;
        var cls = Client.PlayerClass;
        double fights = 0;
        if (bank != null && cls != null)
            fights = bank.MonsterExposure(cls.Value, monster.Name, Client.Level) / 8.0;
        double deathRate = deaths / Math.Max(1.0, fights);
        if (fights >= 5)
        {
            if (deathRate < 0.1) return false;   // we handle it fine, whatever its worst hit looks like
            if (deathRate >= 0.25) return true;
        }

        // Not enough experience yet: judge by the worst hit. Classes that can fight from range (and kite)
        // only fear things that can kill them outright; melee classes fear anything over half their HP.
        double limit = CanFightFromRange ? 1.0 : 0.5;
        if (dmg > maxHP * limit) return true;

        // Other agents (or we) died to this monster recently at about this level.
        if (deaths < 2.0) return false;
        return deathRate >= (CanFightFromRange ? 0.5 : 0.25);
    }

    /// <summary>True when this agent can currently hurt monsters from a distance and retreats while doing so.</summary>
    protected virtual bool CanFightFromRange => false;

    private async Task<bool> RetreatFromMonsterAsync(MapData map, Point current, TrackedObject monster)
    {
        var dir = Functions.DirectionFromPoint(monster.Location, current);
        var obstacles = MovementHelper.BuildObstacles(Client);
        Point dest = current;
        for (int i = 1; i <= DangerousMonsterRange; i++)
        {
            var p = Functions.PointMove(current, dir, i);
            if (!map.IsWalkable(p.X, p.Y) || obstacles.Contains(p)) break;
            dest = p;
        }
        if (dest != current)
        {
            var path = await FindPathAsync(map, current, dest);
            if (path.Count > 0)
                return await MoveAlongPathAsync(path, dest);
        }
        return false;
    }

    private async Task<bool> AvoidDangerousMonstersAsync(MapData map, Point current)
    {
        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type != ObjectType.Monster || obj.Dead || obj.Hidden) continue;
            if (!IsDangerousMonster(obj)) continue;
            int dist = Functions.MaxDistance(current, obj.Location);
            if (dist <= DangerousMonsterRange)
            {
                IgnoreMonster(obj.Id);
                bool moved = await RetreatFromMonsterAsync(map, current, obj);
                return moved;
            }
        }
        return false;
    }

    // ---- Door hunting: a map we cannot leave (arrived by a one-way teleport, the way out never seen) ----
    private string? _huntMap;
    private int _noRouteCount;
    private readonly HashSet<Point> _huntVisited = new();
    private const int NoRouteBeforeHunt = 3;

    /// <summary>Called when no known route leads out of this map. After a few misses the bot starts to hunt for the exit.</summary>
    private void NoteNoRoute()
    {
        string here = string.IsNullOrEmpty(Client.CurrentMapFile) ? string.Empty : Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
        if (!string.Equals(here, _huntMap, StringComparison.OrdinalIgnoreCase))
        {
            _huntMap = here;
            _noRouteCount = 0;
            _huntVisited.Clear();
        }
        if (++_noRouteCount == NoRouteBeforeHunt)
            Client.Log($"No known way out of {here}: walking every cell to find the exit");
    }

    /// <summary>
    /// While hunting for an exit, the nearest cell not stood on yet. Walking onto the exit makes the usual map-change
    /// code record the door, which is how every other door was learned. Null when not hunting.
    /// </summary>
    private Point? PickDoorHuntPoint(MapData map, Point current)
    {
        string here = string.IsNullOrEmpty(Client.CurrentMapFile) ? string.Empty : Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
        if (!string.Equals(here, _huntMap, StringComparison.OrdinalIgnoreCase) || _noRouteCount < NoRouteBeforeHunt)
            return null;

        for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
                _huntVisited.Add(new Point(current.X + dx, current.Y + dy));

        Point? best = null;
        int bestDist = int.MaxValue;
        foreach (var cell in map.WalkableCells)
        {
            if (_huntVisited.Contains(cell) || Client.BlockingCells.Contains(cell)) continue;
            int d = Functions.MaxDistance(current, cell);
            if (d < bestDist) { bestDist = d; best = cell; }
        }
        if (best == null)
        {
            _huntVisited.Clear();   // everything seen: start over (the exit may have been blocked by a crowd)
            return null;
        }
        return best;
    }

    protected async Task<bool> TravelToMapAsync(string destMapFile)
    {
        if (GameClock.UtcNow < _travelPauseUntil)
            return false;

        Client.Log($"Finding travel path to {Path.GetFileNameWithoutExtension(destMapFile)}");
        var path = MovementHelper.FindTravelPath(Client, destMapFile);
        Client.Log(path == null ? "Travel path not found" : $"Travel path has {path.Count} steps");
        if (path == null)
        {
            NoteNoRoute();
            _travelPath = null;
            _searchDestination = null;
            _lastRoamDirection = null;
            _travelDestinationMap = null;
            _travelPauseUntil = GameClock.UtcNow + TimeSpan.FromSeconds(10);
            _nextBestMapCheck = GameClock.UtcNow + TimeSpan.FromSeconds(10);
            Client.Travelling = false;
            return false;
        }

        if (path.Count == 0)
        {
            _travelPath = null;
            _searchDestination = null;
            _lastRoamDirection = null;
            _travelDestinationMap = null;
            Client.Travelling = false;
            return true;
        }

        _travelPath = path;
        _travelIndex = 0;
        _travelDestinationMap = Path.GetFileNameWithoutExtension(destMapFile);
        Client.Travelling = true;
        await Client.EnsureMountedAsync();
        UpdateTravelDestination();
        return true;
    }

    private void UpdateTravelDestination()
    {
        if (_travelPath == null) return;
        if (_travelIndex >= _travelPath.Count)
        {
            _travelPath = null;
            _searchDestination = null;
            _lastRoamDirection = null;
            _travelDestinationMap = null;
            Client.Travelling = false;
            Client.UpdateAction("roaming...");
            return;
        }

        string current = Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
        var step = _travelPath[_travelIndex];

        if (current == step.DestinationMap)
        {
            _travelIndex++;
            if (_travelIndex >= _travelPath.Count)
            {
                _travelPath = null;
                _searchDestination = null;
                _lastRoamDirection = null;
                _travelDestinationMap = null;
                Client.Travelling = false;
                Client.UpdateAction("roaming...");
                return;
            }
            step = _travelPath[_travelIndex];
        }
        else if (current != step.SourceMap)
        {
            _travelPath = null;
            _searchDestination = null;
            _lastRoamDirection = null;
            _travelDestinationMap = null;
            Client.Travelling = false;
            Client.UpdateAction("roaming...");
            return;
        }

        if (step.NpcPath != null)
        {
            // an NPC teleport: we walk up to the NPC and talk to it (UseNpcTeleportStepAsync), not onto a door cell
            _searchDestination = null;
            return;
        }

        var dest = new Point(step.SourceX, step.SourceY);
        if (_searchDestination == null || _searchDestination.Value != dest)
        {
            _searchDestination = dest;
            _currentRoamPath = null;
            _nextPathFindTime = DateTime.MinValue;
            _lastRoamDirection = null;
            Client.Log($"Travel destination set to {dest.X},{dest.Y} on {step.SourceMap}");
        }
    }

    // ---- Random Teleport scrolls: faster travel and a way out of dead ends ----
    private const int RandomTeleportStock = 30;
    private const int RandomTeleportMinDistance = 40;   // don't bother when already this close
    private const int RandomTeleportMaxPerTrip = 6;
    private static readonly TimeSpan RandomTeleportCooldown = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RoamTeleportAfter = TimeSpan.FromSeconds(90);
    private DateTime _nextRandomTeleportTime = DateTime.MinValue;
    private Point _rtDestination = new(-1, -1);
    private Point _rtLoggedFor = new(-1, -1);
    private int _rtCount;
    private DateTime _lastRoamTick = DateTime.MinValue;
    private DateTime _roamStreakStart = DateTime.MinValue;
    private readonly Dictionary<(string Map, Point Dest), double> _meanDistanceCache = new();

    /// <summary>Average distance from <paramref name="dest"/> to a uniformly random walkable cell.</summary>
    private double MeanDistanceTo(MapData map, string mapFile, Point dest)
    {
        if (_meanDistanceCache.TryGetValue((mapFile, dest), out var cached)) return cached;
        double sum = 0;
        int n = 0;
        for (int i = 0; i < 3000 && n < 300; i++)
        {
            int x = Random.Next(map.Width), y = Random.Next(map.Height);
            if (!map.IsWalkable(x, y)) continue;
            sum += Functions.MaxDistance(new Point(x, y), dest);
            n++;
        }
        double mean = n == 0 ? double.MaxValue : sum / n;
        _meanDistanceCache[(mapFile, dest)] = mean;
        return mean;
    }

    private async Task<bool> UseRandomTeleportScrollAsync(string reason)
    {
        if (GameClock.UtcNow < _nextRandomTeleportTime) return false;
        if (Client.RandomTeleportAllowedHere == false) return false;
        var scroll = Client.FindRandomTeleport();
        if (scroll == null) return false;

        bool moved = await Client.UseRandomTeleportAsync(scroll);
        _nextRandomTeleportTime = GameClock.UtcNow + (moved ? RandomTeleportCooldown : TimeSpan.FromSeconds(30));
        if (moved)
        {
            Client.Log($"Used random teleport ({reason}), now at {Client.CurrentLocation.X},{Client.CurrentLocation.Y}");
            _currentRoamPath = null;
            _searchDestination = reason == "travel" ? _searchDestination : null;
            _lostTargetLocation = null;
            _lostTargetPath = null;
            _nextPathFindTime = DateTime.MinValue;
        }
        return moved;
    }

    /// <summary>While travelling to a far destination on this map, gamble on a random teleport when the
    /// current spot is farther away than a random cell would be on average.</summary>
    private async Task TryRandomTeleportTowardAsync(Point dest)
    {
        if (GameClock.UtcNow < _nextRandomTeleportTime) return;
        var map = Client.CurrentMap;
        if (map == null || string.IsNullOrEmpty(Client.CurrentMapFile)) return;
        if (Client.RandomTeleportAllowedHere == false) return;

        if (dest != _rtDestination)
        {
            _rtDestination = dest;
            _rtCount = 0;
        }
        if (_rtCount >= RandomTeleportMaxPerTrip) return;

        int dist = Functions.MaxDistance(Client.CurrentLocation, dest);
        if (dist < RandomTeleportMinDistance) return;
        double mean = MeanDistanceTo(map, Client.CurrentMapFile, dest);
        bool haveScroll = Client.FindRandomTeleport() != null;
        if (dist <= mean * 0.8 || !haveScroll)
        {
            if (_rtLoggedFor != dest)
            {
                _rtLoggedFor = dest;
                Client.Log(haveScroll
                    ? $"Not teleporting: {dist} cells to {dest.X},{dest.Y}, a random cell averages {mean:0} away"
                    : "Not teleporting: no random teleport scroll in inventory");
            }
            return;
        }

        _rtCount++;
        await UseRandomTeleportScrollAsync("travel");
    }

    /// <summary>After a long stretch of finding nothing to fight on the map we chose to be on, hop elsewhere.</summary>
    private async Task<bool> TryRoamRandomTeleportAsync()
    {
        var now = GameClock.UtcNow;
        if (now - _lastRoamTick > TimeSpan.FromSeconds(8))
            _roamStreakStart = now;
        _lastRoamTick = now;
        if (now - _roamStreakStart < RoamTeleportAfter) return false;
        if (string.IsNullOrEmpty(_currentBestMap) || string.IsNullOrEmpty(Client.CurrentMapFile)) return false;
        if (!string.Equals(_currentBestMap, Path.GetFileNameWithoutExtension(Client.CurrentMapFile),
                StringComparison.OrdinalIgnoreCase)) return false;

        _roamStreakStart = now;
        return await UseRandomTeleportScrollAsync("roam");
    }

    private async Task ProcessBestMapAsync()
    {
        while (_nudgeQueue.TryDequeue(out var nudge))
            ApplyNudge(nudge.Command, nudge.DoorCell);

        if (Client.IgnoreNpcInteractions ||
            _buyingItems || _sellingItems || _repairingItems ||
            GameClock.UtcNow < _travelPauseUntil)
            return;

        if (_nudgeMap != null && !NudgeActive)
        {
            ClearNudge();
            _nextBestMapCheck = GameClock.UtcNow;
        }
        if (NudgeActive && _nudgeOriginMap != null && !string.IsNullOrEmpty(Client.CurrentMapFile))
        {
            // the nudge cell moved us to a new map: stay there and let it explore
            string now = Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
            if (string.Equals(now, _nudgeOriginMap, StringComparison.OrdinalIgnoreCase))
                _nudgeSeenOrigin = true;
            else if (_nudgeSeenOrigin)
            {
                Client.Log($"Nudge led to {now}, staying here");
                _nudgeMap = now;
                _nudgeOriginMap = null;
                _nudgePoint = null;
                _nudgeUntil = GameClock.UtcNow + NudgeDuration;
            }
        }
        if (NudgeActive)
        {
            _currentBestMap = _nudgeMap;
            _nextBestMapCheck = _nudgeUntil;
        }

        // A map picked only to try it out: if nothing at all was killed there after a while (a house, a dead end, no
        // monsters in reach), move on now instead of idling out the whole half hour with a crowd of other bots.
        if (_exploreMap != null && GameClock.UtcNow >= _exploreCheckAt)
        {
            string here = string.IsNullOrEmpty(Client.CurrentMapFile) ? string.Empty :
                Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
            if (string.Equals(here, _exploreMap, StringComparison.OrdinalIgnoreCase) && Client.TotalKills == _exploreKills)
            {
                Client.Log($"Nothing to kill on {here}, trying elsewhere");
                _nextBestMapCheck = GameClock.UtcNow;
            }
            _exploreMap = null;
        }

        if (GameClock.UtcNow >= _nextBestMapCheck)
        {
            // look again every half hour; one check in six tries a map we have no record of at this level, since
            // the best maps are only ever found by trying them
            _nextBestMapCheck = GameClock.UtcNow + TimeSpan.FromMinutes(30);
            string? selected = Client.GetBestMapForLevel();
            bool exploringNow = false;
            // (low levels already level well where they are and mostly waste the long walks, so they rarely wander)
            if (selected == null || _forceExplore || Random.Next(Client.Level >= 10 ? 6 : 20) == 0)
            {
                exploringNow = true;
                _forceExplore = false;
                var explore = Client.GetRandomExplorationMap();
                selected = string.IsNullOrEmpty(explore) ? _currentBestMap : explore;
            }

            _exploreMap = exploringNow ? selected : null;
            _exploreKills = Client.TotalKills;
            _exploreCheckAt = GameClock.UtcNow + ExploreGiveUp;

            if (selected != _currentBestMap)
            {
                _currentBestMap = selected;
                var currentMap = string.IsNullOrEmpty(Client.CurrentMapFile) ? null :
                    Path.GetFileNameWithoutExtension(Client.CurrentMapFile);
                if (!string.Equals(selected, currentMap, StringComparison.OrdinalIgnoreCase))
                {
                    TriggerInventoryRefresh();
                    var cantAfford = await SellRepairAndBuyAsync();
                    if (!InventoryNeedsRefresh() || cantAfford)
                        _refreshInventory = false;
                }
                // force path recalculation if destination changes or interval lapses
                _travelPath = null;
                Client.Travelling = false;
                _travelDestinationMap = null;
            }
        }

        if (_currentBestMap == null)
            return;

        var target = Path.Combine(MapManager.MapDirectory, _currentBestMap + ".map");
        if (!string.Equals(Client.CurrentMapFile, target, StringComparison.OrdinalIgnoreCase))
        {
            if (_travelPath == null)
            {
                if (!await OnBeginTravelToBestMapAsync())
                    return;
                Client.LeaveGroup();
                Client.Log($"Travelling to best map {_currentBestMap}");
                await TryFeedMountAsync();
                if (!await TravelToMapAsync(target))
                {
                    if (NudgeActive)
                    {
                        Client.Log($"No known route to {_nudgeMap}, cancelling nudge");
                        ClearNudge();
                    }
                    _nextBestMapCheck = GameClock.UtcNow + TimeSpan.FromSeconds(10);
                    return;
                }
                _currentRoamPath = null;
                _lostTargetLocation = null;
                _lostTargetPath = null;
                _currentTarget = null;
            }
        }
        else if (NudgeActive)
        {
            await ProcessNudgeWalkAsync();
        }
    }

    private static bool MatchesDesiredItem(UserItem item, DesiredItem desired)
    {
        if (item.Info == null) return false;
        if (item.Info.Type != desired.Type) return false;
        if (desired.Shape.HasValue && item.Info.Shape != desired.Shape.Value) return false;
        if (desired.HpPotion.HasValue)
        {
            bool healsHP = item.Info.Stats[Stat.HP] > 0 || item.Info.Stats[Stat.HPRatePercent] > 0;
            bool healsMP = item.Info.Stats[Stat.MP] > 0 || item.Info.Stats[Stat.MPRatePercent] > 0;
            if (desired.HpPotion.Value && !healsHP) return false;
            if (!desired.HpPotion.Value && !healsMP) return false;
        }

        return true;
    }

    private Dictionary<UserItem, ushort> GetItemKeepCounts(IEnumerable<UserItem> inventory)
    {
        var keep = new Dictionary<UserItem, ushort>();
        int maxWeight = Client.GetMaxBagWeight();

        // Keep any potential equipment upgrades
        var equipment = Client.Equipment;
        if (equipment != null)
        {
            // Create mutable list so each item can only fill a single slot
            var available = inventory.ToList();

            for (int slot = 0; slot < equipment.Count; slot++)
            {
                var equipSlot = (EquipmentSlot)slot;
                if (equipSlot == EquipmentSlot.Torch) continue;

                UserItem? current = equipment[slot];
                UserItem? bestItem = GetBestItemForSlot(equipSlot, available, current);

                if (bestItem != null && bestItem != current)
                {
                    keep[bestItem] = bestItem.Count;
                    int idx = available.IndexOf(bestItem);
                    if (idx >= 0) available[idx] = null; // don't reuse same item
                }
            }

            var mount = equipment.Count > (int)EquipmentSlot.Mount ? equipment[(int)EquipmentSlot.Mount] : null;
            if (mount != null)
            {
                for (int slot = 0; slot < mount.Slots.Length; slot++)
                {
                    var mountSlot = (MountSlot)slot;
                    UserItem? current = mount.Slots[slot];
                    UserItem? bestItem = GetBestMountItemForSlot(mountSlot, available, current);
                    if (bestItem != null && bestItem != current)
                    {
                        keep[bestItem] = bestItem.Count;
                        int idx = available.IndexOf(bestItem);
                        if (idx >= 0) available[idx] = null;
                    }
                }
            }
        }

        // Never sell skill books I still want to learn (e.g. level requirement not reached yet).
        foreach (var book in inventory)
        {
            if (book != null && Client.IsUnlearnedBookForMe(book))
                keep[book] = book.Count;
        }

        // Keep desired items up to the configured quota
        foreach (var desired in DesiredItems)
        {
            var matching = inventory.Where(i => MatchesDesiredItem(i, desired)).ToList();

            if (desired.Count.HasValue)
            {
                int remaining = desired.Count.Value;
                if (equipment != null)
                {
                    remaining -= equipment
                        .Where(i => i != null && MatchesDesiredItem(i!, desired))
                        .Sum(i => i!.Count);
                    var mountItem = equipment.Count > (int)EquipmentSlot.Mount ? equipment[(int)EquipmentSlot.Mount] : null;
                    if (mountItem != null)
                        remaining -= mountItem.Slots
                            .Where(i => i != null && MatchesDesiredItem(i!, desired))
                            .Sum(i => i!.Count);
                }

                if (remaining > 0)
                {
                    foreach (var item in matching.OrderByDescending(i => i.Weight))
                    {
                        if (remaining <= 0) break;
                        ushort already = keep.TryGetValue(item, out var val) ? val : (ushort)0;
                        int available = item.Count - already;
                        if (available <= 0) continue;
                        ushort amount = (ushort)Math.Min(available, remaining);
                        keep[item] = (ushort)(already + amount);
                        remaining -= amount;
                    }
                }
            }

            if (desired.WeightFraction > 0)
            {
                int requiredWeight = (int)Math.Ceiling(maxWeight * desired.WeightFraction);
                int current = matching.Sum(i =>
                {
                    ushort kept = keep.TryGetValue(i, out var val) ? val : (ushort)0;
                    return i.Info!.Weight * kept;
                });
                foreach (var item in matching.OrderByDescending(i => i.Weight))
                {
                    if (current >= requiredWeight) break;
                    ushort already = keep.TryGetValue(item, out var val) ? val : (ushort)0;
                    if (item.Info == null) continue;
                    int available = item.Count - already;
                    if (available <= 0) continue;
                    int weightPer = item.Info.Weight;
                    int needed = (requiredWeight - current + weightPer - 1) / weightPer;
                    int add = Math.Min(available, needed);
                    keep[item] = (ushort)(already + add);
                    current += add * weightPer;
                }
            }
        }

        return keep;
    }

    private enum NpcInteractionResult
    {
        Success,
        PathFailed,
        NpcNotFound,
        CantAfford,
        InventoryFull
    }

    protected virtual Task BeforeNpcInteractionAsync(Point location, uint npcId, NpcEntry? entry, NpcInteractionType interactionType)
        => Task.CompletedTask;

    protected virtual Task AfterNpcInteractionAsync(Point location, uint npcId, NpcEntry? entry, NpcInteractionType interactionType)
        => Task.CompletedTask;

    private async Task<NpcInteractionResult> InteractWithNpcAsync(Point location, uint npcId, NpcEntry? entry,
        NpcInteractionType interactionType, IReadOnlyList<(UserItem item, ushort count)>? sellItems = null)
    {
        await BeforeNpcInteractionAsync(location, npcId, entry, interactionType);
        try
        {
            if (GameClock.UtcNow < _travelPauseUntil)
            {
                Client.Log("NPC pathing paused");
                Client.UpdateAction("roaming...");
                return NpcInteractionResult.PathFailed;
            }

            await TryFeedMountAsync();

            Client.Log($"Moving to NPC {entry?.Name ?? npcId.ToString()} at {location.X},{location.Y}");
            bool reached = await Client.MoveWithinRangeAsync(location, npcId, NpcInteractionRange, interactionType, WalkDelay, entry?.MapFile);
            if (!reached)
            {
                Client.Log($"Could not path to {entry?.Name ?? npcId.ToString()}");
                return NpcInteractionResult.PathFailed;
            }

            if (npcId == 0 && entry != null)
                npcId = await Client.ResolveNpcIdAsync(entry);

            if (npcId == 0)
            {
                Client.Log($"Could not find NPC to {interactionType.ToString().ToLower()}");
                if (entry != null)
                    Client.HandleMissingNpc(entry, location, NpcInteractionRange);
                return NpcInteractionResult.NpcNotFound;
            }

            switch (interactionType)
            {
                case NpcInteractionType.General:
                    if (entry != null)
                        Client.StartNpcInteraction(npcId, entry);
                    break;
                case NpcInteractionType.Buying:
                    var buyResult = await Client.BuyNeededItemsAtNpcAsync(npcId);
                    if (buyResult == BuyItemsResult.CantAfford)
                        return NpcInteractionResult.CantAfford;
                    if (buyResult == BuyItemsResult.InventoryFull)
                        return NpcInteractionResult.InventoryFull;
                    break;
                case NpcInteractionType.Selling:
                    if (sellItems != null)
                    {
                        await Client.SellItemsToNpcAsync(npcId, sellItems);
                        Client.Log($"Finished selling to {entry?.Name ?? npcId.ToString()}");
                    }
                    break;
                case NpcInteractionType.Repairing:
                    if (await Client.RepairItemsAtNpcAsync(npcId))
                        return NpcInteractionResult.CantAfford;
                    Client.Log($"Finished repairing at {entry?.Name ?? npcId.ToString()}");
                    break;
            }

            return NpcInteractionResult.Success;
        }
        finally
        {
            await AfterNpcInteractionAsync(location, npcId, entry, interactionType);
        }
    }

    private string? _exploreMap;
    private int _exploreKills;
    private DateTime _exploreCheckAt = DateTime.MinValue;
    private static readonly TimeSpan ExploreGiveUp = TimeSpan.FromMinutes(10);
    private DateTime _nextAutoRepairTrip = DateTime.MinValue;
    private int _refreshRounds;
    private const int MaxRefreshRounds = 2;
    private DateTime _nextRefreshAllowed = DateTime.MinValue;
    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromMinutes(15);
    private DateTime _nextAutoSellTrip = DateTime.MinValue;
    private static readonly TimeSpan AutoSellCooldown = TimeSpan.FromMinutes(10);

    private async Task HandleInventoryAsync(bool force = false, bool keepIgnore = false)
    {
        if (_sellingItems) return;
        var inventory = Client.Inventory;
        if (inventory == null) return;

        bool full = !Client.HasFreeBagSpace();
        bool heavy = Client.GetCurrentBagWeight() >= Client.GetMaxBagWeight() * 0.9;
        if (!force && !full && !heavy) return;
        // A full bag the NPCs will not take (or an NPC that does not answer) must not send the bot shopping again
        // every few seconds: an automatic trip happens at most once per cooldown.
        if (!force)
        {
            if (GameClock.UtcNow < _nextAutoSellTrip) return;
            _nextAutoSellTrip = GameClock.UtcNow + AutoSellCooldown;
        }

        var items = inventory
            .Where(i => i != null && i.Info != null &&
                        !i.Info.Bind.HasFlag(BindMode.DontSell))
            .ToList();
        var keepCounts = GetItemKeepCounts(items);
        var sellGroups = items
            .Select(i => {
                ushort keep = keepCounts.TryGetValue(i, out var k) ? k : (ushort)0;
                ushort sell = (ushort)Math.Max(i.Count - keep, 0);
                return (item: i, sell);
            })
            .Where(t => t.sell > 0)
            .GroupBy(t => t.item!.Info!.Type)
            .ToDictionary(g => g.Key, g => g.ToList());

        _sellingItems = true;
        Client.UpdateAction("selling items");
        Client.IgnoreNpcInteractions = true;
        while (sellGroups.Count > 0)
        {
            var types = sellGroups.Keys.ToList();
            if (!Client.TryFindNearestNpc(types, out var npcId, out var loc, out var entry, out var matchedTypes))
                break;

            int count = matchedTypes.Sum(t => sellGroups[t].Sum(x => x.sell));
            Client.Log($"Heading to {entry?.Name ?? "unknown npc"} at {loc.X},{loc.Y} to sell {count} items");

            var sellItems = matchedTypes.SelectMany(t => sellGroups[t]).Where(x => x.item != null).ToList();
            var result = await InteractWithNpcAsync(loc, npcId, entry, NpcInteractionType.Selling, sellItems);

            if (result == NpcInteractionResult.Success)
            {
                foreach (var t in matchedTypes)
                    sellGroups.Remove(t);
            }
            else
            {
                if (result == NpcInteractionResult.NpcNotFound)
                    continue;
                break;
            }
        }
        if (!keepIgnore)
        {
            Client.IgnoreNpcInteractions = false;
            Client.ResumeNpcInteractions();
        }
        _sellingItems = false;
        Client.UpdateAction("roaming...");
        await ResolveNearbyGoodsAsync();
    }

    private async Task HandleStorageAsync()
    {
        if (GameClock.UtcNow < _travelPauseUntil) return;

        bool needToStore = Client.PendingStorageItems.Any();
        bool storageLoaded = Client.Storage != null;

        if (!needToStore && storageLoaded)
        {
            Client.Log("Storage already loaded, checking stored items for upgrades");
            await Client.CheckStorageForUpgradesAsync();
            return;
        }

        // Nothing to put away: do not walk to the storage NPC just to load it. With many agents this made the whole
        // population queue up at one NPC on every shopping trip.
        if (!needToStore)
            return;

        if (!Client.TryFindNearestStorageNpc(out var npcId, out var loc, out var entry))
            return;

        if (entry != null)
            Client.Log($"I am heading to {entry.Name} at {loc.X}, {loc.Y} to access storage");

        Client.UpdateAction("accessing storage...");
        bool reached = await Client.MoveWithinRangeAsync(loc, npcId, NpcInteractionRange, NpcInteractionType.Storing, WalkDelay, entry?.MapFile);
        if (!reached) return;

        if (npcId == 0 && entry != null)
        {
            npcId = await Client.ResolveNpcIdAsync(entry);
            if (npcId == 0)
            {
                Client.HandleMissingNpc(entry, loc, NpcInteractionRange);
                return;
            }
        }
        if (npcId == 0) return;

        bool opened = await Client.OpenStorageAsync(npcId);
        if (!opened)
        {
            Client.LogError($"Failed to open storage with NPC {entry?.Name ?? npcId.ToString()}");
            Client.UpdateAction("roaming...");
            return;
        }

        foreach (var item in Client.PendingStorageItems.ToList())
        {
            if (!Client.HasFreeStorageSpace()) break;
            await Client.StoreItemAsync(item);
        }

        await Client.CheckStorageForUpgradesAsync();
    }

    private async Task<bool> HandleEquipmentRepairsAsync(bool force = false, bool keepIgnore = false)
    {
        bool cantAfford = false;
        if (_repairingItems) return cantAfford;
        var equipment = Client.Equipment;
        if (equipment == null) return cantAfford;

        var toRepair = equipment
            .Where(i => i != null && i.Info != null &&
                        i.Info.Type != ItemType.Torch &&
                        i.Info.Type != ItemType.Mount &&
                        i.CurrentDura < i.MaxDura &&
                        !i.Info.Bind.HasFlag(BindMode.DontRepair))
            .ToList();
        if (toRepair.Count == 0) return cantAfford;

        bool urgent = toRepair.Any(i => i.MaxDura > 0 && i.CurrentDura <= i.MaxDura * 0.05);
        if (!force && !urgent) return cantAfford;
        if (!force)
        {
            // an urgent repair that no repairer can do must not send the bot back every few seconds
            if (GameClock.UtcNow < _nextAutoRepairTrip) return cantAfford;
            _nextAutoRepairTrip = GameClock.UtcNow + AutoSellCooldown;
        }

        _repairingItems = true;
        Client.UpdateAction("repairing items...");
        Client.IgnoreNpcInteractions = true;

        var types = toRepair.Select(i => i!.Info!.Type).Distinct().ToList();
        while (types.Count > 0)
        {
            if (!Client.TryFindNearestRepairNpc(types, out var npcId, out var loc, out var entry, out var matched))
                break;

            if (entry != null)
            {
                var itemNames = toRepair.Where(i => i.Info != null && matched.Contains(i.Info.Type))
                    .Select(i => i.Info!.FriendlyName)
                    .ToList();
                if (itemNames.Count > 0)
                    Client.Log($"I am heading to {entry.Name} at {loc.X}, {loc.Y} to repair {string.Join(", ", itemNames)}");
            }

            var result = await InteractWithNpcAsync(loc, npcId, entry, NpcInteractionType.Repairing);

            if (result == NpcInteractionResult.Success)
            {
                foreach (var t in matched)
                    types.Remove(t);
            }
            else
            {
                if (result == NpcInteractionResult.CantAfford)
                    cantAfford = true;
                break;
            }
        }

        if (!keepIgnore)
        {
            Client.IgnoreNpcInteractions = false;
            Client.ResumeNpcInteractions();
        }
        _repairingItems = false;
        Client.UpdateAction("roaming...");
        await ResolveNearbyGoodsAsync();
        return cantAfford;
    }

    private bool NeedMoreOfDesiredItem(DesiredItem desired)
    {
        var inventory = Client.Inventory;
        if (inventory == null) return false;
        var matching = inventory.Where(i => i != null && MatchesDesiredItem(i!, desired)).ToList();

        int count = Client.GetDesiredItemCount(desired);

        if (desired.Count.HasValue)
            return count < desired.Count.Value;

        if (desired.WeightFraction > 0)
        {
            int requiredWeight = (int)Math.Ceiling(Client.GetMaxBagWeight() * desired.WeightFraction);
            int currentWeight = matching.Sum(i => i!.Weight);
            return currentWeight < requiredWeight;
        }

        return false;
    }

    private HashSet<ItemType> GetNeededBuyTypes()
    {
        var needed = new HashSet<ItemType>();
        foreach (var d in DesiredItems)
            if (NeedMoreOfDesiredItem(d))
                needed.Add(d.Type);
        foreach (var info in Client.GetEquipmentUpgradeBuyTypes())
            needed.Add(info.Type);
        if (Client.AnyNpcHasLearnableBook())
            needed.Add(ItemType.Book);
        return needed;
    }

    private void UpdatePendingBuyTypes()
    {
        _pendingBuyTypes = GetNeededBuyTypes();
        _buyAttempted = false;
    }

    private void RefreshPendingBuyTypes(IEnumerable<ItemType>? types = null)
    {
        var toCheck = types != null ? types.ToList() : _pendingBuyTypes.ToList();
        foreach (var type in toCheck)
        {
            var desired = DesiredItems.Where(d => d.Type == type).ToList();
            if (desired.Count == 0 || desired.All(d => !NeedMoreOfDesiredItem(d)))
                _pendingBuyTypes.Remove(type);
        }
    }

    private async Task<bool> HandleBuyingItemsAsync(bool keepIgnore = false)
    {
        bool cantAfford = false;
        if (_buyingItems || _buyAttempted) return cantAfford;

        if (_pendingBuyTypes.Count == 0) return cantAfford;

        if (!keepIgnore && NeedsImmediateSellOrRepair())
        {
            if (GameClock.UtcNow >= _nextRefreshAllowed)
                TriggerInventoryRefresh();
            return cantAfford;
        }

        _buyAttempted = true;
        _buyingItems = true;
        Client.UpdateAction("buying items");
        Client.IgnoreNpcInteractions = true;

        try
        {
            while (_pendingBuyTypes.Count > 0)
            {
                uint npcId = 0;
                Point loc = default;
                NpcEntry? entry = null;
                var matched = new List<ItemType>();

                EquipmentUpgradeInfo? upgrade = null;
                foreach (var t in _pendingBuyTypes)
                {
                    if (Client.TryGetEquipmentUpgradeTarget(t, out var info))
                    {
                        upgrade = info;
                        break;
                    }
                }

                if (upgrade != null)
                {
                    entry = upgrade.Npc;
                    loc = new Point(entry.X, entry.Y);
                    matched.Add(upgrade.Type);
                }
                else if (_pendingBuyTypes.Contains(ItemType.Book) && Client.TryFindNearestLearnableBookNpc(out npcId, out loc, out entry))
                {
                    matched.Add(ItemType.Book);
                }
                else
                {
                    DesiredItem? target = null;
                    foreach (var desired in DesiredItems)
                    {
                        if (!_pendingBuyTypes.Contains(desired.Type) || !NeedMoreOfDesiredItem(desired)) continue;
                        if (Client.TryFindNearestBuyNpc(desired, out npcId, out loc, out entry, includeUnknowns: false))
                        {
                            target = desired;
                            matched.Add(desired.Type);
                            break;
                        }
                    }

                    if (target == null)
                        break;
                }

                if (entry != null)
                    Client.Log($"Heading to {entry.Name} at {loc.X}, {loc.Y} to buy {string.Join(", ", matched.Select(t => t.ToString()))}");

                // A shop where the last visit bought nothing is not worth walking back to straight away.
                if (entry != null && _npcBuyBlockedUntil.TryGetValue(entry.Name, out var blockedUntil) &&
                    GameClock.UtcNow < blockedUntil)
                {
                    foreach (var t in matched) _pendingBuyTypes.Remove(t);
                    continue;
                }

                var bookCandidates = matched.Contains(ItemType.Book) && entry != null
                    ? Client.BookCandidatesAt(entry) : new List<int>();

                uint goldBefore = Client.Gold;
                int itemsBefore = Client.Inventory?.Count(i => i != null) ?? 0;
                var result = await InteractWithNpcAsync(loc, npcId, entry, NpcInteractionType.Buying);
                bool boughtSomething = Client.Gold < goldBefore ||
                                       (Client.Inventory?.Count(i => i != null) ?? 0) > itemsBefore;
                if (entry != null && !boughtSomething)
                {
                    _npcBuyBlockedUntil[entry.Name] = GameClock.UtcNow + TimeSpan.FromMinutes(10);
                    foreach (var t in matched) _pendingBuyTypes.Remove(t);
                }

                if (bookCandidates.Count > 0)
                {
                    Client.RecordBookOutcome(bookCandidates);
                    // Whatever happened, do not queue the same book again until something changes.
                    _pendingBuyTypes.Remove(ItemType.Book);
                }

                RefreshPendingBuyTypes();

                if (result != NpcInteractionResult.Success)
                {
                    if (result == NpcInteractionResult.CantAfford)
                        cantAfford = true;
                    else if (result == NpcInteractionResult.InventoryFull)
                        TriggerInventoryRefresh();
                    break;
                }
            }
        }
        finally
        {
            if (!keepIgnore)
            {
                Client.IgnoreNpcInteractions = false;
                Client.ResumeNpcInteractions();
            }
            RefreshPendingBuyTypes();
            _buyingItems = false;
            Client.UpdateAction("roaming...");
            await ResolveNearbyGoodsAsync();
            UpdateTravelDestination();
        }
        return cantAfford;
    }

    private async Task<bool> SellRepairAndBuyAsync()
    {
        await WaitForInventoryTeleportAsync();
        await BeforeNpcInteractionAsync(Client.CurrentLocation, 0, null, NpcInteractionType.General);
        try
        {
            Client.IgnoreNpcInteractions = true;
            try
            {
                await HandleStorageAsync();
                await HandleInventoryAsync(true, true);
                bool cantAfford = await HandleEquipmentRepairsAsync(true, true);
                UpdatePendingBuyTypes();
                cantAfford |= await HandleBuyingItemsAsync(true);
                await ResolveNearbyGoodsAsync();
                return cantAfford;
            }
            finally
            {
                Client.IgnoreNpcInteractions = false;
                Client.ResumeNpcInteractions();
            }
        }
        finally
        {
            await AfterNpcInteractionAsync(Client.CurrentLocation, 0, null, NpcInteractionType.General);
        }
    }

    private readonly Dictionary<string, DateTime> _npcBuyBlockedUntil = new();
    private DateTime _nextBookCheck = DateTime.MinValue;
    private int _lastBookTripLevel = -1;
    private DateTime _nextBookTrip = DateTime.MinValue;

    /// <summary>
    /// Skill books: go shopping when a known NPC sells a book I can learn, and otherwise go look at NPCs nobody has
    /// opened yet until a book seller is found. Everything is read from the item data and NPC pages at runtime.
    /// </summary>
    private async Task HandleSkillBooksAsync()
    {
        if (GameClock.UtcNow < _nextBookCheck) return;
        if (_refreshInventory || _buyingItems || _sellingItems || Client.IsProcessingNpc) return;
        _nextBookCheck = GameClock.UtcNow + TimeSpan.FromSeconds(60);

        if (Client.AnyNpcHasLearnableBook())
        {
            // At most one book trip per 15 game minutes and per level. A book-only purchase, not a full
            // sell/repair/storage round (those made agents spend half their time shopping).
            if (_lastBookTripLevel != Client.Level && GameClock.UtcNow >= _nextBookTrip)
            {
                _lastBookTripLevel = Client.Level;
                _nextBookTrip = GameClock.UtcNow + TimeSpan.FromMinutes(15);
                Client.Log("A skill book I can learn is for sale - going to buy it");
                _pendingBuyTypes = new HashSet<ItemType> { ItemType.Book };
                _buyAttempted = false;
                await HandleBuyingItemsAsync();
            }
            return;
        }

        if (Client.KnowsBookSellerForMyClass()) return; // known, just too expensive / too high level for now

        if (!Client.TryFindNearestUnexploredNpc(GoodsResolveDistance, out var npcId, out var loc, out var entry) || entry == null)
            return;

        Client.MarkNpcExplored(entry);
        Client.UpdateAction($"exploring npc {entry.Name}");
        Client.Log($"Looking for a skill book seller - checking {entry.Name} at {loc.X}, {loc.Y}");

        Client.IgnoreNpcInteractions = true;
        try
        {
            bool reached = await Client.MoveWithinRangeAsync(loc, npcId, NpcInteractionRange, NpcInteractionType.Buying, WalkDelay, entry.MapFile);
            if (!reached) return;

            if (npcId == 0)
            {
                npcId = await Client.ResolveNpcIdAsync(entry);
                if (npcId == 0)
                {
                    Client.HandleMissingNpc(entry, loc, NpcInteractionRange);
                    return;
                }
            }

            await Client.OpenBuyPageAsync(npcId);
        }
        finally
        {
            Client.IgnoreNpcInteractions = false;
            Client.ResumeNpcInteractions();
            Client.UpdateAction("roaming...");
            _nextBookCheck = GameClock.UtcNow + TimeSpan.FromSeconds(20);
        }
    }

    private async Task ResolveNearbyGoodsAsync()
    {
        if (GameClock.UtcNow < _travelPauseUntil) return;

        if (!Client.TryFindNearestUnresolvedGoodsNpc(GoodsResolveDistance, out var npcId, out var loc, out var entry))
            return;

        Client.UpdateAction(entry != null ? $"resolving npc {entry.Name}" : "resolving npc");

        Client.IgnoreNpcInteractions = true;
        try
        {
            if (entry != null)
                Client.Log($"Resolving goods at {entry.Name} at {loc.X}, {loc.Y}");

            bool reached = await Client.MoveWithinRangeAsync(loc, npcId, NpcInteractionRange, NpcInteractionType.Buying, WalkDelay, entry?.MapFile);
            if (!reached)
                return;

            if (npcId == 0 && entry != null)
            {
                npcId = await Client.ResolveNpcIdAsync(entry);
                if (npcId == 0)
                {
                    Client.HandleMissingNpc(entry, loc, NpcInteractionRange);
                    return;
                }
            }

            if (npcId != 0)
                await Client.OpenBuyPageAsync(npcId);
        }
        finally
        {
            Client.IgnoreNpcInteractions = false;
            Client.ResumeNpcInteractions();
            Client.UpdateAction("roaming...");
        }
    }

    private bool InventoryNeedsRefresh()
    {
        if (_pendingBuyTypes.Count > 0)
            return true;

        var equipment = Client.Equipment;
        if (equipment != null && equipment.Any(i => i != null && i.Info != null && i.Info.Type != ItemType.Torch && i.Info.Type != ItemType.Mount && i.CurrentDura < i.MaxDura))
            return true;

        var inventory = Client.Inventory;
        if (inventory != null)
        {
            var items = inventory.Where(i => i != null && i.Info != null).ToList();
            var keepCounts = GetItemKeepCounts(items);
            if (items.Any(i =>
            {
                ushort keep = keepCounts.TryGetValue(i, out var k) ? k : (ushort)0;
                return i.Count > keep;
            }))
                return true;
        }

        return false;
    }

    private bool NeedsImmediateSellOrRepair()
    {
        bool bagFull = !Client.HasFreeBagSpace() ||
            Client.GetCurrentBagWeight() >= Client.GetMaxBagWeight() * 0.9;

        bool needRepair = false;
        var equipment = Client.Equipment;
        if (equipment != null)
        {
            needRepair = equipment.Any(i => i != null && i.Info != null &&
                i.Info.Type != ItemType.Torch && i.MaxDura > 0 &&
                i.CurrentDura <= Math.Max(1, i.MaxDura * 0.02));
        }

        return bagFull || needRepair;
    }

    public virtual async Task RunAsync()
    {
        Point current;
        _nextBestMapCheck = GameClock.UtcNow;
        _lastStationaryLocation = Client.CurrentLocation;
        _stationarySince = GameClock.UtcNow;
        _lastMoveOrAttackTime = GameClock.UtcNow;
        _buyAttempted = false;
        await Client.SetAllowGroupAsync(true);
        while (!Client.Disconnected)
        {
            Client.StartCycle();
            if (await HandleReviveAsync())
                continue;

            if (await HandleHarvestingAsync())
                continue;

            if (Client.MovementSavePending)
            {
                if (_movementSaveSince == DateTime.MinValue)
                    _movementSaveSince = GameClock.UtcNow;
                else if (GameClock.UtcNow - _movementSaveSince > TimeSpan.FromSeconds(5))
                {
                    Client.Log("Movement save stuck, clearing");
                    Client.ForceClearMovementSave();
                    _movementSaveSince = DateTime.MinValue;
                }

                await GameClock.Delay(WalkDelay);
                continue;
            }
            else
            {
                _movementSaveSince = DateTime.MinValue;
            }

            // a queued instruction (or an unfinished one) outranks shopping: apply it first
            while (_nudgeQueue.TryDequeue(out var queued))
                ApplyNudge(queued.Command, queued.DoorCell);

            if (!_refreshInventory && NeedsImmediateSellOrRepair() && !NudgePriority &&
                GameClock.UtcNow >= _nextRefreshAllowed)
                TriggerInventoryRefresh();

            if (!Client.IsGrouped)
                Client.ProcessMapExpRateInterval();
            if (NudgePriority)
            {
                // shopping is postponed (_refreshInventory / pending buys stay set and resume afterwards)
            }
            else if (_refreshInventory)
            {
                var cantAfford = await SellRepairAndBuyAsync();
                // A shopping round that cannot finish (an NPC that is out of reach, items nobody buys, worn gear no
                // repairer takes) used to repeat forever, each time with a town teleport: the bot never left town.
                // Two rounds at most, then it goes back to work and may try again after a rest.
                _refreshRounds++;
                if (!InventoryNeedsRefresh() || cantAfford || _refreshRounds >= MaxRefreshRounds)
                {
                    _refreshInventory = false;
                    _refreshRounds = 0;
                    _nextRefreshAllowed = GameClock.UtcNow + RefreshCooldown;
                }
            }
            else
            {
                await HandleBuyingItemsAsync();
                await HandleSkillBooksAsync();
                await HandleNpcExplorationAsync();
            }
            if (!NudgePriority)
                await HandleTradingAsync();
            await HandleGroupingAsync();
            _nudgeStepped = false;
            await ProcessBestMapAsync();
            if (_nudgeStepped)
            {
                // the nudge walk owns movement this tick; keep healing but don't roam/chase
                _nudgeStepped = false;
                await TryUsePotionsAsync();
                await GameClock.Delay(WalkDelay);
                continue;
            }
            UpdateTravelDestination();
            bool traveling = _travelPath != null && GameClock.UtcNow >= _travelPauseUntil;
            if (traveling)
            {
                _currentTarget = null;
                _lostTargetLocation = null;
                _lostTargetPath = null;
            }
            if (Client.IsProcessingNpc)
            {
                await GameClock.Delay(WalkDelay);
                continue;
            }

            if (traveling && !Client.Dead && CurrentNpcTravelStep() is { } npcStep)
            {
                await UseNpcTeleportStepAsync(npcStep);
                await GameClock.Delay(WalkDelay);
                continue;
            }

            if (traveling && _searchDestination.HasValue && !Client.Dead)
                await TryRandomTeleportTowardAsync(_searchDestination.Value);

            if (GameClock.UtcNow >= _nextEquipCheck)
            {
                await CheckEquipmentAsync();
                _nextEquipCheck = GameClock.UtcNow + EquipCheckInterval;
            }

            await HandleEquipmentRepairsAsync();

            await TryUsePotionsAsync();

            await HandleInventoryAsync();

            await TryFeedMountAsync();

            if (Client.GetCurrentBagWeight() > Client.GetMaxBagWeight() && Client.LastPickedItem != null)
            {
                Client.Log("Overweight detected, dropping last picked item");
                var drop = Client.LastPickedItem;
                await Client.DropItemAsync(drop);
                if (drop?.Info != null)
                {
                    // item may spawn on any adjacent cell so ignore all nearby copies
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            var loc = new Point(Client.CurrentLocation.X + dx, Client.CurrentLocation.Y + dy);
                            IgnoreItem(loc, drop.Info.FriendlyName, DroppedItemRetryDelay);
                        }
                    }
                }
            }

            foreach (var kv in _itemRetryTimes.ToList())
                if (GameClock.UtcNow >= kv.Value.RetryAt)
                    _itemRetryTimes.Remove(kv.Key);

            foreach (var kv in _monsterIgnoreTimes.ToList())
                if (GameClock.UtcNow >= kv.Value)
                    _monsterIgnoreTimes.Remove(kv.Key);

            if (!Client.IsProcessingNpc && GameClock.UtcNow >= _travelPauseUntil && Client.TryDequeueNpc(out var npcId, out var entry))
            {
                var npcLoc = new Point(entry.X, entry.Y);
                _ = await InteractWithNpcAsync(npcLoc, npcId, entry, NpcInteractionType.General);
                await GameClock.Delay(WalkDelay);
                continue;
            }

            var map = Client.CurrentMap;
            if (map == null || !Client.IsMapLoaded)
            {
                await GameClock.Delay(WalkDelay);
                continue;
            }

            current = Client.CurrentLocation;
            if (await TryMaintainGroupSpacingAsync(map, current))
                continue;
            if (await AvoidDangerousMonstersAsync(map, current))
            {
                await GameClock.Delay(WalkDelay);
                continue;
            }
            var currentTarget = _currentTarget;
            if (currentTarget != null && !Client.TrackedObjects.ContainsKey(currentTarget.Id))
            {
                _lostTargetLocation = currentTarget.Location;
                _lostTargetPath = null;
                _currentRoamPath = null;
                _currentTarget = null;
                _nextPathFindTime = DateTime.MinValue;
            }
            currentTarget = _currentTarget;
            if (currentTarget != null && currentTarget.Type == ObjectType.Monster)
            {
                if (currentTarget.Dead || currentTarget.Hidden)
                {
                    _nextTargetSwitchTime = DateTime.MinValue;
                    if (currentTarget.Hidden)
                    {
                        _lostTargetLocation = currentTarget.Location;
                        _lostTargetPath = null;
                        _currentRoamPath = null;
                    }
                    _currentTarget = null;
                    _nextPathFindTime = DateTime.MinValue;
                }
            }
            int distance = 0;
            TrackedObject? closest = traveling ? null : FindClosestTarget(current, out distance);

            currentTarget = _currentTarget;
            if (!traveling && currentTarget != null && currentTarget.Type == ObjectType.Monster &&
                !currentTarget.Dead &&
                Client.TrackedObjects.ContainsKey(currentTarget.Id) &&
                closest != null && closest.Type == ObjectType.Monster &&
                closest.Id != currentTarget.Id &&
                GameClock.UtcNow < _nextTargetSwitchTime)
            {
                closest = currentTarget;
                distance = Functions.MaxDistance(current, currentTarget.Location);
            }

            if (closest != null)
            {
                _currentRoamPath = null;
                _lostTargetLocation = null;
                _lostTargetPath = null;
                _nextPathFindTime = DateTime.MinValue;
                if (_currentTarget?.Id != closest.Id)
                {
                    Client.Log($"I have targeted {closest.Name} at {closest.Location.X}, {closest.Location.Y}");
                    _currentTarget = closest;
                    if (closest.Type == ObjectType.Monster)
                        _nextTargetSwitchTime = GameClock.UtcNow + TargetSwitchInterval;
                }

                bool moved = await MoveToTargetAsync(map, current, closest, closest.Type == ObjectType.Item ? 0 : 1);
                if (!moved)
                {
                    await AttackTargetAsync(closest, current);
                }
            }
            else
            {
                _currentTarget = null;
                if (!traveling && _lostTargetLocation.HasValue)
                {
                    if (Functions.MaxDistance(current, _lostTargetLocation.Value) <= 0)
                    {
                        _lostTargetLocation = null;
                        _lostTargetPath = null;
                    }
                    else
                    {
                        if (_lostTargetPath == null || _lostTargetPath.Count <= 1)
                        {
                            if (GameClock.UtcNow >= _nextPathFindTime)
                            {
                                _lostTargetPath = await FindPathAsync(map, current, _lostTargetLocation.Value);
                                Client.Log($"Lost target path length {_lostTargetPath.Count}");
                                _nextPathFindTime = GameClock.UtcNow + RoamPathFindInterval;
                                if (_lostTargetPath.Count == 0)
                                {
                                    _lostTargetLocation = null;
                                    _lostTargetPath = null;
                                }
                            }
                        }

                        if (_lostTargetPath != null && _lostTargetPath.Count > 0)
                        {
                            var lostPath = _lostTargetPath;
                            bool moved = await MoveAlongPathAsync(lostPath, _lostTargetLocation.Value);

                            if (_lostTargetPath == lostPath)
                            {
                                if (!moved)
                                {
                                    _lostTargetPath = null;
                                    _nextPathFindTime = GameClock.UtcNow + FailedPathFindDelay;
                                }
                                else if (lostPath.Count <= 1)
                                {
                                    _lostTargetPath = null;
                                    _nextPathFindTime = GameClock.UtcNow + FailedPathFindDelay;
                                }
                            }
                        }
                    }
                }

                if (!traveling && !_lostTargetLocation.HasValue)
                {
                    if (await TryRoamRandomTeleportAsync())
                        continue;

                    if (await TryMaintainGroupSpacingAsync(map, current))
                    {
                        _searchDestination = null;
                        _currentRoamPath = null;
                        _lastRoamDirection = null;
                        continue;
                    }

                    if (_searchDestination == null ||
                        Functions.MaxDistance(current, _searchDestination.Value) <= 1 ||
                        !map.IsWalkable(_searchDestination.Value.X, _searchDestination.Value.Y) ||
                        Client.BlockingCells.Contains(_searchDestination.Value))
                    {
                        _searchDestination = PickDoorHuntPoint(map, current) ?? GetRandomPoint(map, Random, current, 50, _lastRoamDirection);
                        _lastRoamDirection = Functions.DirectionFromPoint(current, _searchDestination.Value);
                        _currentRoamPath = null;
                        _nextPathFindTime = DateTime.MinValue;
                        Client.Log($"No targets nearby, searching at {_searchDestination.Value.X}, {_searchDestination.Value.Y}");
                    }

                    if (_currentRoamPath == null || _currentRoamPath.Count <= 1)
                    {
                        if (GameClock.UtcNow >= _nextPathFindTime)
                        {
                            _currentRoamPath = await FindPathAsync(map, current, _searchDestination.Value, 0, 0);
                            Client.Log($"Roam path length {_currentRoamPath.Count}");
                            _nextPathFindTime = GameClock.UtcNow + RoamPathFindInterval;
                            if (_currentRoamPath.Count == 0)
                            {
                                _currentRoamPath = null;
                                _searchDestination = null;
                                _lastRoamDirection = null;
                                _nextPathFindTime = GameClock.UtcNow + FailedPathFindDelay;
                                await GameClock.Delay(WalkDelay);
                                continue;
                            }
                        }
                    }

                    if (_currentRoamPath != null && _currentRoamPath.Count > 0)
                    {
                        bool moved = await MoveAlongPathAsync(_currentRoamPath, _searchDestination.Value);
                        if (!moved)
                        {
                            _currentRoamPath = null;
                            _searchDestination = null;
                            _lastRoamDirection = null;
                            _nextPathFindTime = GameClock.UtcNow + FailedPathFindDelay;
                        }
                        else if (_currentRoamPath?.Count <= 1)
                        {
                            _currentRoamPath = null;
                            _nextPathFindTime = GameClock.UtcNow + FailedPathFindDelay;
                        }
                    }
                }
                else if (traveling && _searchDestination.HasValue)
                {
                    if (_currentRoamPath == null || _currentRoamPath.Count < 1)
                    {
                        if (GameClock.UtcNow >= _nextPathFindTime)
                        {
                            _currentRoamPath = await FindPathAsync(map, current, _searchDestination.Value, 0, 0);
                            Client.Log($"Travel roam path length {_currentRoamPath.Count}");
                            //_nextPathFindTime = GameClock.UtcNow + TravelPathFindInterval;
                            if (_currentRoamPath.Count == 0)
                            {
                                _travelPath = null;
                                _searchDestination = null;
                                _currentRoamPath = null;
                                _lastRoamDirection = null;
                                _travelDestinationMap = null;
                                _travelPauseUntil = GameClock.UtcNow + TimeSpan.FromSeconds(10);
                                _nextBestMapCheck = GameClock.UtcNow + TimeSpan.FromSeconds(10);
                                Client.Travelling = false;
                                traveling = false;
                            }
                        }
                    }

                    if (traveling && _currentRoamPath != null && _currentRoamPath.Count >= 1)
                    {
                        var roamPath = _currentRoamPath;
                        bool moved = await MoveAlongPathAsync(roamPath, _searchDestination.Value);

                        if (_currentRoamPath == roamPath)
                        {
                            if (!moved)
                            {
                                _currentRoamPath = null;
                                //_nextPathFindTime = GameClock.UtcNow + FailedTravelPathFindDelay;
                            }
                            else if (roamPath.Count <= 1)
                            {
                                _currentRoamPath = null;
                                _nextPathFindTime = GameClock.UtcNow + FailedTravelPathFindDelay;
                            }
                        }
                    }
                }
                if (traveling && _searchDestination.HasValue)
                {
                    if (Client.CurrentLocation == _searchDestination.Value)
                    {
                        if (_travelStuckSince == DateTime.MinValue)
                            _travelStuckSince = GameClock.UtcNow;
                        else if (GameClock.UtcNow - _travelStuckSince > TimeSpan.FromSeconds(5))
                        {
                            var dir = (MirDirection)Random.Next(8);
                            await Client.TurnAsync(dir);
                            _travelStuckSince = GameClock.UtcNow;
                        }
                    }
                    else
                    {
                        _travelStuckSince = DateTime.MinValue;
                    }
                }
            }

            if (_sellingItems)
            {
                Client.UpdateAction("selling items");
            }
            else if (_repairingItems)
            {
                Client.UpdateAction("repairing items...");
            }
            else if (_buyingItems)
            {
                Client.UpdateAction("buying items");
            }
            else if (traveling)
            {
                if (!string.IsNullOrEmpty(_travelDestinationMap))
                    Client.UpdateAction($"travelling to {_travelDestinationMap}...");
                else
                    Client.UpdateAction("travelling...");
            }
            else if (_currentTarget != null && _currentTarget.Type == ObjectType.Monster)
            {
                Client.UpdateAction(GetMonsterTargetAction(_currentTarget));
            }
            else
            {
                Client.UpdateAction("roaming...");
            }

            if (Client.CurrentLocation != _lastStationaryLocation)
            {
                _lastStationaryLocation = Client.CurrentLocation;
                _stationarySince = GameClock.UtcNow;
            }
            else if (_stationarySince != DateTime.MinValue &&
                     GameClock.UtcNow - _stationarySince > TimeSpan.FromSeconds(5) &&
                     !traveling &&
                     !_sellingItems && !_repairingItems && !_buyingItems &&
                     !Client.IsProcessingNpc)
            {
                var dir = (MirDirection)Random.Next(8);
                await Client.TurnAsync(dir);
                _stationarySince = GameClock.UtcNow;

                // Reset roaming state if we've been stuck for a while
                _searchDestination = null;
                _currentRoamPath = null;
                _lostTargetLocation = null;
                _lostTargetPath = null;
                _travelPath = null;
                Client.Travelling = false;
                _travelDestinationMap = null;
                _nextPathFindTime = DateTime.MinValue;
                Client.Log("Roaming reset due to inactivity");
            }

            if (GameClock.UtcNow - _lastMoveOrAttackTime > TimeSpan.FromSeconds(60) &&
                GameClock.UtcNow >= _nextTownTeleportTime)
            {
                var teleport = Client.FindTownTeleport();
                if (teleport != null)
                {
                    var mapChange = Client.WaitForMapChangeAsync(waitForNextMap: true);
                    await Client.UseItemAsync(teleport);
                    string name = teleport.Info?.FriendlyName ?? "town teleport";
                    Client.Log($"Used {name} due to inactivity");
                    await mapChange;
                    await Client.RecordSafezoneAsync();
                    _nextTownTeleportTime = GameClock.UtcNow + TimeSpan.FromMinutes(1);
                    _lastMoveOrAttackTime = GameClock.UtcNow;
                }
            }

            await GameClock.Delay(WalkDelay);
        }
    }

    private async Task<bool> HandleReviveAsync()
    {
        if (!Client.Dead) return false;
        _currentTarget = null;
        Client.UpdateAction("reviving");
        if (!_sentRevive)
        {
            await Client.TownReviveAsync();
            _sentRevive = true;
            TriggerInventoryRefresh();
        }
        await GameClock.Delay(WalkDelay);
        if (!Client.Dead) _sentRevive = false;
        return true;
    }

    protected void RecordAttackTime()
    {
        _lastMoveOrAttackTime = GameClock.UtcNow;
        _stationarySince = _lastMoveOrAttackTime;
        _nextAttackTime = _lastMoveOrAttackTime + TimeSpan.FromMilliseconds(AttackDelay);
    }

    protected virtual IEnumerable<Spell> GetAttackSpells()
    {
        yield break;
    }

    private int GetMinAttackSpellCost()
    {
        int minCost = int.MaxValue;
        int level = Client.Level;
        foreach (var spell in GetAttackSpells())
        {
            var magic = Client.Magics.FirstOrDefault(m => m.Spell == spell);
            if (magic == null) continue;

            int availableLevel = 0;
            if (level >= magic.Level3) availableLevel = 3;
            else if (level >= magic.Level2) availableLevel = 2;
            else if (level >= magic.Level1) availableLevel = 1;

            int castLevel = Math.Min(magic.Level + 1, availableLevel);
            if (castLevel == 0) continue;

            int cost = magic.BaseCost + magic.LevelCost * (castLevel - 1);
            if (cost < minCost)
                minCost = cost;
        }

        return minCost == int.MaxValue ? 0 : minCost;
    }

    protected ClientMagic? GetMagic(Spell spell)
        => Client.Magics.FirstOrDefault(m => m.Spell == spell);

    protected ClientMagic? GetBestMagic(params Spell[] spells)
    {
        ClientMagic? best = null;
        int bestReq = -1;
        int bestCastLevel = 0;
        int mp = Client.MP;
        int playerLevel = Client.Level;
        foreach (var magic in Client.Magics)
        {
            if (Array.IndexOf(spells, magic.Spell) < 0) continue;

            int availableLevel = 0;
            if (playerLevel >= magic.Level3) availableLevel = 3;
            else if (playerLevel >= magic.Level2) availableLevel = 2;
            else if (playerLevel >= magic.Level1) availableLevel = 1;

            int castLevel = Math.Min(magic.Level + 1, availableLevel);
            if (castLevel == 0) continue;

            int cost = magic.BaseCost + magic.LevelCost * (castLevel - 1);
            if (cost > mp) continue;

            int req = availableLevel switch
            {
                3 => magic.Level3,
                2 => magic.Level2,
                _ => magic.Level1
            };

            if (best == null)
            {
                best = magic;
                bestReq = req;
                bestCastLevel = castLevel;
                continue;
            }

            int bestCost = best.BaseCost + best.LevelCost * (bestCastLevel - 1);
            if (req > bestReq || (req == bestReq && cost > bestCost))
            {
                best = magic;
                bestReq = req;
                bestCastLevel = castLevel;
            }
        }
        return best;
    }

    protected async Task AttackWithSpellAsync(Point current, TrackedObject monster, Spell spell)
    {
        var dir = Functions.DirectionFromPoint(current, monster.Location);
        Client.SkillTargetName = monster.Name;
        var magic = spell == Spell.None ? null : GetMagic(spell);
        Client.NoteSkillUse(spell, magic == null ? 0 : GameClient.GetMagicCost(magic));
        await Client.AttackAsync(dir, spell);
        RecordAttackTime();
    }

    // ------------------------------------------------------------------------------------------------
    // Skill framework shared by every class AI.
    //
    // Everything numeric (level requirements, MP cost, range, cooldown) comes from the server via
    // ClientMagic, and which attack is best is learned from observed damage stored in the shared
    // SkillStatsMemoryBank, so it adapts to any database.
    // ------------------------------------------------------------------------------------------------

    protected int HpPercent => Client.GetMaxHP() <= 0 ? 100 : Client.HP * 100 / Client.GetMaxHP();
    protected int MpPercent => Client.GetMaxMP() <= 0 ? 100 : Client.MP * 100 / Client.GetMaxMP();

    /// <summary>One way of attacking right now. Only add options that are ready and affordable.</summary>
    protected sealed class SkillOption
    {
        public Spell Spell;
        public int MpCost;
        /// <summary>True for Magic packets (global spell delay applies); false for Attack packets.</summary>
        public bool IsCast;
        public Func<Task> Execute = () => Task.CompletedTask;
    }

    /// <summary>The plain, no skill attack. Always available as a fallback and learned like any other skill.</summary>
    protected SkillOption PlainAttackOption(Point current, TrackedObject monster)
        => new SkillOption
        {
            Spell = Spell.None,
            Execute = () => AttackWithSpellAsync(current, monster, Spell.None)
        };

    /// <summary>An attack sent as an Attack packet carrying a spell (Slaying, Thrusting, HalfMoon...). Null if unusable.</summary>
    protected SkillOption? AttackPacketOption(Spell spell, Point current, TrackedObject monster)
    {
        var magic = GetMagic(spell);
        if (magic == null) return null;
        int cost = GameClient.GetMagicCost(magic);
        if (cost > Client.MP) return null;
        return new SkillOption
        {
            Spell = spell,
            MpCost = cost,
            Execute = () => AttackWithSpellAsync(current, monster, spell)
        };
    }

    /// <summary>An attack sent as a Magic packet. Null when unknown, on cooldown or too expensive.</summary>
    protected SkillOption? CastOption(Spell spell, TrackedObject monster, Point current, Point? targetLocation = null, bool selfTarget = false)
    {
        if (!Client.IsSpellReady(spell)) return null;
        var magic = GetMagic(spell)!;
        int cost = GameClient.GetMagicCost(magic);
        var loc = targetLocation ?? monster.Location;
        return new SkillOption
        {
            Spell = spell,
            MpCost = cost,
            IsCast = true,
            Execute = () => CastAttackSpellAsync(spell, monster, current, loc, selfTarget)
        };
    }

    protected async Task CastAttackSpellAsync(Spell spell, TrackedObject monster, Point current, Point location, bool selfTarget = false)
    {
        var magic = GetMagic(spell);
        if (magic == null) return;
        var dir = Functions.DirectionFromPoint(current, monster.Location);
        Client.SkillTargetName = monster.Name;
        Client.NoteSkillUse(spell, GameClient.GetMagicCost(magic));
        await Client.CastMagicAsync(spell, dir, location, selfTarget ? Client.ObjectId : monster.Id);
        RecordAttackTime();
    }

    private readonly Random _skillRandom = new();

    /// <summary>
    /// Picks the attack with the best learned damage per second (or per MP when mana is low) and runs it.
    /// Skills the class has not tried enough are tried first, so the shared bank fills itself in and
    /// every agent of the class benefits. Returns false when there were no options.
    /// </summary>
    protected async Task<bool> UseBestAttackAsync(TrackedObject monster, IEnumerable<SkillOption?> options)
    {
        var list = options.Where(o => o != null).Select(o => o!).ToList();
        if (list.Count == 0) return false;

        var chosen = ChooseBestOption(monster, list);
        await chosen.Execute();
        return true;
    }

    protected SkillOption ChooseBestOption(TrackedObject monster, List<SkillOption> list)
    {
        var bank = Client.SkillStats;
        var cls = Client.PlayerClass;
        if (list.Count == 1 || bank == null || cls == null)
            return list[0];

        // 1. Explore: anything this class has barely tried gets tried first.
        var untried = list.Where(o => bank.TotalUses(cls.Value, o.Spell) < SkillStatsMemoryBank.TrustedUses).ToList();
        if (untried.Count > 0)
            return untried[_skillRandom.Next(untried.Count)];

        // 2. Exploit: expected damage per second, or per MP when running low on mana.
        bool lowMana = MpPercent < 35;
        SkillOption best = list[0];
        double bestScore = double.MinValue;
        foreach (var opt in list)
        {
            var s = bank.Query(cls.Value, opt.Spell, monster.Name, Client.Level);
            double cycle = s.CycleMs > 0
                ? s.CycleMs
                : Math.Max(AttackDelay, opt.IsCast ? GameClient.GlobalSpellDelayMs(opt.Spell) : 0);
            double dps = s.AvgDamage / Math.Max(200, cycle) * 1000.0;
            double score = lowMana ? dps / (1.0 + (opt.MpCost > 0 ? opt.MpCost : s.MpPerUse)) : dps;
            // Keep a little noise so a skill that got unlucky early can recover.
            score *= 0.95 + _skillRandom.NextDouble() * 0.1;
            if (score > bestScore)
            {
                bestScore = score;
                best = opt;
            }
        }
        return best;
    }

    private readonly Dictionary<Spell, DateTime> _nextBuffTry = new();

    /// <summary>
    /// Casts a self buff/utility spell when it is ready and <paramref name="needed"/> says it is missing.
    /// Retries are throttled so a buff that cannot be detected is not spammed. Returns true if a cast was sent.
    /// </summary>
    protected async Task<bool> TryCastSelfAsync(Spell spell, Func<bool> needed, int minMpPercent = 0, int retrySeconds = 6,
        Point? target = null, uint? targetId = null)
    {
        if (MpPercent < minMpPercent) return false;
        if (!Client.IsSpellReady(spell)) return false;
        if (_nextBuffTry.TryGetValue(spell, out var next) && GameClock.UtcNow < next) return false;
        if (!needed()) return false;

        _nextBuffTry[spell] = GameClock.UtcNow.AddSeconds(retrySeconds);
        var here = Client.CurrentLocation;
        await Client.CastMagicAsync(spell, MirDirection.Up, target ?? here, targetId ?? Client.ObjectId);
        RecordAttackTime();
        return true;
    }

    /// <summary>Toggle spells (DoubleSlash, Thrusting...) are switched on once the server confirms we know them.</summary>
    protected async Task EnsureToggleAsync(Spell spell, bool desired)
    {
        if (!Client.HasMagic(spell)) return;
        if (Client.IsToggled(spell) == desired) return;
        await Client.ToggleSpellAsync(spell, desired);
    }

    /// <summary>Number of living, non-tamed monsters within <paramref name="range"/> of <paramref name="centre"/>.</summary>
    protected int CountMonstersNear(Point centre, int range)
        => Client.TrackedObjects.Values.Count(o => o.Type == ObjectType.Monster && !o.Dead && !o.Tamed &&
                                                    !string.IsNullOrEmpty(o.Name) &&
                                                    Functions.MaxDistance(centre, o.Location) <= range);

    protected static bool CanCast(MapData map, Point from, Point to)
    {
        Point location = from;
        while (location != to)
        {
            MirDirection dir = Functions.DirectionFromPoint(location, to);
            location = Functions.PointMove(location, dir, 1);
            if (location.X < 0 || location.Y < 0 ||
                location.X >= map.Width || location.Y >= map.Height)
                return false;
            if (!map.IsWalkable(location.X, location.Y))
                return false;
        }
        return true;
    }

    protected HashSet<Point> BuildObstacles(MapData map)
    {
        var obstacles = MovementHelper.BuildObstacles(Client);
        var dirs = new[]
        {
            new Point(0, -1), new Point(1, 0), new Point(0, 1), new Point(-1, 0),
            new Point(1, -1), new Point(1, 1), new Point(-1, 1), new Point(-1, -1)
        };
        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type != ObjectType.Monster || obj.Dead) continue;
            obstacles.Add(obj.Location);
            foreach (var d in dirs)
            {
                var p = new Point(obj.Location.X + d.X, obj.Location.Y + d.Y);
                if (map.IsWalkable(p.X, p.Y))
                    obstacles.Add(p);
            }
        }
        return obstacles;
    }

    protected async Task<List<Point>> FindBufferedPathAsync(MapData map, Point start, Point dest, int radius)
    {
        var obstacles = BuildObstacles(map);
        var path = await PathFinder.FindPathAsync(map, start, dest, obstacles, radius);
        if (path.Count == 0)
            path = await MovementHelper.FindPathAsync(Client, map, start, dest, 0, radius);
        return path;
    }

    protected virtual async Task AttackMonsterAsync(TrackedObject monster, Point current)
    {
        var dir = Functions.DirectionFromPoint(current, monster.Location);
        await Client.AttackAsync(dir, Spell.None);
        RecordAttackTime();
    }

    private async Task<bool> HandleHarvestingAsync()
    {
        if (!Client.IsHarvesting) return false;

        var current = Client.CurrentLocation;
        if (Client.TryGetNearbyHarvestInterruptingMonster(out var monster, out int dist))
        {
            Client.CancelHarvesting();
            if (monster != null && dist <= 1)
                await AttackTargetAsync(monster, current);
            return false;
        }

        Client.UpdateAction("harvesting");
        await GameClock.Delay(WalkDelay);
        return true;
    }
}
