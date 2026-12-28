using System.Collections.Frozen;
using Core.Domain.Entities;
using Core.GameWorld.Combat;
using Core.GameWorld.Combat.Abilities;
using Core.GameWorld.Combat.AutoAttack;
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
    internal static readonly AbilityDefinition TrainingBolt = CreateTrainingBolt(30_000, 15);

    private static AbilityDefinition CreateTrainingBolt(ushort cooldownMs, byte apCost) => new()
    {
        Entry = 9900, Name = "Training Bolt", CareerLine = 1, MasteryTree = 0, MinimumRank = 1,
        AbilityType = AbilityType.Verbal, Origin = AbilityOrigin.Standard, EffectId = 123,
        // Leave time for the peer to turn and move after observing the cast-start packet.
        TargetType = CommandTargetType.Enemy, Range = 100, CastTime = 1500, ApCost = apCost, Cooldown = cooldownMs,
        Commands =
        [
            new AbilityCommandDefinition
            {
                EffectType = AbilityEffectType.DealDamage, TargetType = CommandTargetType.Enemy,
                Damage = new DamageDefinition
                {
                    MinDamage = 100, MaxDamage = 100, DamageType = DamageType.RawDamage,
                    DamageVariance = 0, NoCrits = true, Undefendable = true
                }
            }
        ]
    };

    internal static GameDataStore CreateData(ushort? boltCooldownMs = null, byte? boltApCost = null)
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
        var bolt = CreateTrainingBolt(boltCooldownMs ?? TrainingBolt.Cooldown, boltApCost ?? TrainingBolt.ApCost);
        var abilities = new AbilityData(
            new[] { bolt }.ToFrozenDictionary(a => a.Entry),
            new Dictionary<byte, AbilityDefinition[]> { [1] = [bolt] }.ToFrozenDictionary(),
            FrozenDictionary<byte, AbilityDefinition[]>.Empty);
        return TestGameData.Create(new CareerStatData(stats.ToFrozenDictionary()), abilities,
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
        ReadAsync((context, _) =>
        {
            var player = context.GetEntity(playerOid) as PlayerEntity
                ?? throw new InvalidOperationException($"No player at OID {playerOid}.");
            return new PlayerSnapshot(player.CharacterId, player.Position, player.IsActive, player.CurrentTargetOid,
                player.AutoAttack.IsAttacking, player.AutoAttack.Target?.ObjectId,
                player.Visibility.Entities.Select(entity => entity.ObjectId).ToArray());
        }, ct);

    public Task<uint> ReadHealthAsync(ushort oid, CancellationToken ct) =>
        ReadAsync((context, _) => (context.GetEntity(oid) as UnitEntity)?.Health.Current
            ?? throw new InvalidOperationException($"No unit at OID {oid}."), ct);

    /// <summary>Advance past a full attack interval on the region clock, including the due tick's entity update.</summary>
    public async Task WaitPastMeleeIntervalAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var until = await ReadAsync((context, tick) =>
        {
            var player = context.GetEntity(playerOid) as PlayerEntity
                ?? throw new InvalidOperationException($"No player at OID {playerOid}.");
            var speed = player.GetWeaponInfo(WeaponSlot.MainHand)?.Speed ?? new AutoAttackConfig().DefaultWeaponSpeed;
            return tick + AutoAttackComponent.ComputeAttackInterval(player, speed);
        }, deadline.Token);

        // Commands run before entity updates. A later tick proves the due update has run.
        long now;
        do
        {
            now = await ReadAsync((_, tick) => tick, deadline.Token);
        } while (now <= until);
    }

    public Task<AbilitySnapshot> ReadAbilityAsync(ushort entry, CancellationToken ct) =>
        ReadAsync((context, tick) =>
        {
            var player = context.GetEntity(playerOid) as PlayerEntity
                ?? throw new InvalidOperationException($"No player at OID {playerOid}.");
            var abilities = player.Abilities;
            return new AbilitySnapshot(player.ActionPoints, abilities.HasActiveCast,
                abilities.IsOnCooldown(entry, tick), abilities.IsOnGlobalCooldown(tick),
                abilities.GetCooldownExpiry(entry));
        }, ct);

    private Task<T> ReadAsync<T>(Func<IRegionActionContext, long, T> snapshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var read = new ReadSnapshot<T>(snapshot);
        region.EnqueueAction(read);
        return read.Result.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    private sealed class ReadSnapshot<T>(Func<IRegionActionContext, long, T> snapshot) : IRegionAction
    {
        public TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Execute(IRegionActionContext context, long tick)
        {
            try { Result.SetResult(snapshot(context, tick)); }
            catch (Exception ex) { Result.SetException(ex); }
        }
    }
}

internal sealed record AbilitySnapshot(int ActionPoints, bool Casting, bool OnCooldown, bool OnGlobalCooldown,
    long CooldownExpiry);

internal sealed record PlayerSnapshot(uint CharacterId, WorldPosition Position, bool IsActive,
    ushort? TargetOid, bool IsAttacking, ushort? AttackTargetOid, IReadOnlyList<ushort> VisibleOids);
