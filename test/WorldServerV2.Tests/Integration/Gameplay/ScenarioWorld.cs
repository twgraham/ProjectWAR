using System.Collections.Frozen;
using Core.Domain.Entities;
using Core.GameWorld.DataStore;
using Core.GameWorld.DataStore.Models;
using Core.GameWorld.Entities;
using Core.GameWorld.Spatial;
using Core.GameWorld.Spawning;
using Core.GameWorld.Stats;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

/// <summary>Scripted world setup and region-thread observations, independent of client requests.</summary>
internal sealed class ScenarioWorld(Region region, IEntityFactory factory, ushort playerOid)
{
    private const uint DummyEntry = 1;

    internal static GameDataStore CreateData()
    {
        var stats = new Dictionary<(byte, byte), CareerStatEntry[]>
        {
            [(1, 10)] = [new(StatId.Strength, 50), new(StatId.Wounds, 100)]
        };
        var zone = new ZoneInfo { ZoneId = 100, Region = 1, OffX = 5, OffY = 5, Name = "TestZone" };
        var dummy = new CreatureProto
        {
            Entry = DummyEntry, Name = "Training Dummy", Model1 = 1234,
            MinLevel = 10, MaxLevel = 10, MinScale = 50, MaxScale = 50,
            WoundsModifier = 100, // Keep post-hit HP above the 16-bit boundary.
            Faction = (byte)CreatureFlags.RealmDestruction, States = [25], FigLeafData = [1, 10]
        };
        return TestGameData.Create(new CareerStatData(stats.ToFrozenDictionary()), AbilityData.Empty,
            zones: [zone], creatures: [dummy]);
    }

    /// <summary>Waits for placement. Visibility is established later in the tick.</summary>
    public async Task<ushort> SpawnTrainingDummyAsync(WorldPosition position, CancellationToken ct,
        uint? maxHealth = null, uint respawnDelayMs = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (position.RegionId != region.RegionId)
            throw new ArgumentException("Spawn must be in the player's region.", nameof(position));

        var creature = factory.CreateCreature(new SpawnDescriptor
        {
            Entry = DummyEntry, RegionId = position.RegionId, ZoneId = position.ZoneId, Position = position,
            RespawnDelayMs = respawnDelayMs
        });
        // Cap the fixture's health before placement, while it is still owned by this thread.
        if (maxHealth is { } hp)
            creature.Health.Max = Math.Min(hp, creature.Health.Max);
        using var reservation = region.ReserveOid();
        creature.AssignOid(reservation);
        await region.AddAsync(creature, position, reservation).WaitAsync(TimeSpan.FromSeconds(5), ct);
        return reservation.Oid;
    }

    public Task<PlayerSnapshot> ReadPlayerAsync(CancellationToken ct) =>
        ReadAsync(context =>
        {
            var player = context.GetEntity(playerOid) as PlayerEntity
                ?? throw new InvalidOperationException($"No player at OID {playerOid}.");
            return new PlayerSnapshot(player.CharacterId, player.Position, player.IsActive, player.CurrentTargetOid,
                player.AutoAttack.IsAttacking, player.AutoAttack.Target?.ObjectId,
                player.Visibility.Entities.Select(entity => entity.ObjectId).ToArray());
        }, ct);

    public Task<uint> ReadHealthAsync(ushort oid, CancellationToken ct) =>
        ReadAsync(context => (context.GetEntity(oid) as UnitEntity)?.Health.Current
            ?? throw new InvalidOperationException($"No unit at OID {oid}."), ct);

    private Task<T> ReadAsync<T>(Func<IRegionActionContext, T> snapshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var read = new ReadSnapshot<T>(snapshot);
        region.EnqueueAction(read);
        return read.Result.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private sealed class ReadSnapshot<T>(Func<IRegionActionContext, T> snapshot) : IRegionAction
    {
        public TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Execute(IRegionActionContext context, long tick)
        {
            try { Result.SetResult(snapshot(context)); }
            catch (Exception ex) { Result.SetException(ex); }
        }
    }
}

internal sealed record PlayerSnapshot(uint CharacterId, WorldPosition Position, bool IsActive,
    ushort? TargetOid, bool IsAttacking, ushort? AttackTargetOid, IReadOnlyList<ushort> VisibleOids);
