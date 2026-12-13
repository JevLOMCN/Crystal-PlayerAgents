using System;
using System.Drawing;
using System.Threading.Tasks;
using Shared;

/// <summary>
/// NPC teleports. Idle bots go and press the buttons of NPCs nobody has fully tried yet and write down what each
/// one does (where it takes you, what it costs, who may use it). When the travel planner later picks such a
/// teleport as part of a route, the bot walks up to the NPC and presses the same buttons.
/// </summary>
public partial class BaseAI
{
    private DateTime _nextNpcExploreCheck = DateTime.MinValue;

    /// <summary>The map file this agent is on (for the shared map-population count).</summary>
    public string? CurrentMapFileName => Client.CurrentMapFile;

    /// <summary>The route step being travelled, if it is an NPC teleport.</summary>
    private MapMovementEntry? CurrentNpcTravelStep()
    {
        if (_travelPath == null || _travelIndex < 0 || _travelIndex >= _travelPath.Count) return null;
        var step = _travelPath[_travelIndex];
        if (step.NpcPath == null) return null;
        string current = System.IO.Path.GetFileNameWithoutExtension(Client.CurrentMapFile) ?? string.Empty;
        return string.Equals(current, step.SourceMap, StringComparison.OrdinalIgnoreCase) ? step : null;
    }

    private static string NpcStepKey(MapMovementEntry step) =>
        $"{step.SourceMap}:{step.SourceX}:{step.SourceY}:{step.NpcPath}";

    private async Task UseNpcTeleportStepAsync(MapMovementEntry step)
    {
        bool ok = false;
        Client.UpdateAction($"teleporting via {step.NpcName}...");
        Client.IgnoreNpcInteractions = true;
        try
        {
            var npcLocation = new Point(step.SourceX, step.SourceY);
            bool reached = await Client.MoveWithinRangeAsync(npcLocation, 0, NpcInteractionRange,
                NpcInteractionType.General, WalkDelay, step.SourceMap);
            if (reached)
            {
                var npc = new NpcEntry { Name = step.NpcName ?? string.Empty, MapFile = step.SourceMap, X = step.SourceX, Y = step.SourceY };
                uint npcId = await Client.ResolveNpcIdAsync(npc);
                if (npcId != 0)
                    ok = await Client.UseNpcTeleportAsync(npc, npcId, step.NpcPath!);
                else
                    Client.Log($"Cannot see {step.NpcName} at {step.SourceX},{step.SourceY}");
            }
        }
        finally
        {
            Client.IgnoreNpcInteractions = false;
            Client.ResumeNpcInteractions();
        }

        if (ok)
        {
            // the planner moves on to the next step when it sees we are on the destination map
            _currentRoamPath = null;
            _searchDestination = null;
            return;
        }

        // this route did not work for us: avoid it for a while and plan again
        Client.BlockNpcTeleport(NpcStepKey(step), TimeSpan.FromMinutes(15));
        _travelPath = null;
        _travelDestinationMap = null;
        Client.Travelling = false;
        _nextBestMapCheck = GameClock.UtcNow;
        Client.UpdateAction("roaming...");
    }

    private async Task HandleNpcExplorationAsync()
    {
        if (NpcButtonMemoryBank.Instance == null) return;
        if (GameClock.UtcNow < _nextNpcExploreCheck) return;
        _nextNpcExploreCheck = GameClock.UtcNow + TimeSpan.FromSeconds(45 + Random.Next(30));
        if (!IsTradeIdle) return;   // alive, healthy, not fighting/shopping/travelling

        if (!Client.TryFindNearestButtonUnexploredNpc(GoodsResolveDistance, out var npcId, out var location, out var entry) ||
            entry == null)
            return;
        if (!NpcButtonMemoryBank.TryClaim(entry)) return;   // another bot is already working through this NPC

        string startMap = Client.CurrentMapFile;
        Client.UpdateAction($"exploring npc {entry.Name}");
        Client.Log($"Trying the buttons of {entry.Name} at {location.X}, {location.Y}");
        Client.IgnoreNpcInteractions = true;
        try
        {
            bool reached = await Client.MoveWithinRangeAsync(location, npcId, NpcInteractionRange,
                NpcInteractionType.General, WalkDelay, entry.MapFile);
            if (!reached) return;

            if (npcId == 0)
            {
                npcId = await Client.ResolveNpcIdAsync(entry);
                if (npcId == 0)
                {
                    Client.HandleMissingNpc(entry, location, NpcInteractionRange);
                    return;
                }
            }

            await Client.ExploreNpcButtonsAsync(npcId, entry);
        }
        finally
        {
            NpcButtonMemoryBank.ReleaseClaim(entry);
            Client.IgnoreNpcInteractions = false;
            Client.ResumeNpcInteractions();
            Client.UpdateAction("roaming...");

            // a teleport may have moved us: forget the old surroundings
            _currentRoamPath = null;
            _searchDestination = null;
            _lostTargetLocation = null;
            _lostTargetPath = null;
            _currentTarget = null;
            if (!string.Equals(startMap, Client.CurrentMapFile, StringComparison.OrdinalIgnoreCase))
                _nextBestMapCheck = GameClock.UtcNow;
        }
    }
}
