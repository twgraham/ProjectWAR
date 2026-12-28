using Core.GameWorld.Combat.Abilities;
using Shouldly;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;
using static WorldServerV2.Tests.Integration.Gameplay.ScenarioWorld;

namespace WorldServerV2.Tests.Integration.Gameplay;

public sealed class AbilityScenarioTests
{
    private const byte Sequence = 7;

    private static async Task<(WorldEntry Entry, ushort Target, uint Health, AbilitySnapshot Before)>
        StartBoltAsync(GameScenario scenario, CancellationToken ct, int distance = 600, uint? maxHealth = null)
    {
        var setup = await PrepareBoltAsync(scenario, ct, distance, maxHealth);
        await BeginBoltAsync(scenario, setup.Entry.Identity.Oid, setup.Target, Sequence, ct);
        return setup;
    }

    private static async Task<(WorldEntry Entry, ushort Target, uint Health, AbilitySnapshot Before)>
        PrepareBoltAsync(GameScenario scenario, CancellationToken ct, int distance, uint? maxHealth = null)
    {
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y - distance }, ct, maxHealth);
        var client = scenario.Client;
        var enemy = await client.WaitForCreatureAsync(ct);
        (await scenario.Targets.SelectEnemyAsync(enemy, ct)).TargetOid.ShouldBe(oid);
        (await scenario.World.ReadPlayerAsync(ct)).IsAttacking.ShouldBeFalse();
        var hp = await scenario.World.ReadHealthAsync(oid, ct);
        var before = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        return (entry, oid, hp, before);
    }

    private static async Task BeginBoltAsync(GameScenario scenario, ushort caster, ushort oid, byte sequence,
        CancellationToken ct)
    {
        await scenario.Abilities.CastAsync(TrainingBolt.Entry, sequence, ct);
        var timer = await scenario.Client.ExpectAsync<CastBarTimerResponse>(Opcodes.F_SET_ABILITY_TIMER, ct);
        timer.TimerType.ShouldBe((byte)1);
        timer.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        timer.CastSequence.ShouldBe(sequence);
        timer.Duration.ShouldBe(TrainingBolt.CastTime);
        var start = await scenario.Client.ExpectAsync<UseAbilityResponse>(Opcodes.F_USE_ABILITY, ct);
        CheckCast(start, caster, oid, 1, sequence);
        start.CastTime.ShouldBe((uint)timer.Duration);
    }

    [Fact]
    public async Task Cast_TurningPreservesCastThenDisplacementInterruptsWithoutCost()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var (entry, oid, hp, before) = await StartBoltAsync(scenario, ct);

        var turned = entry.Player.Position with { Heading = 0 };
        turned.Heading.ShouldNotBe(entry.Player.Position.Heading);
        await scenario.Movement.SendPositionAsync(turned, ct);
        // The pong orders the handler; the region read follows its queued movement.
        await scenario.Client.PingAsync(ct);
        (await scenario.World.ReadPlayerAsync(ct)).Position.ShouldBe(turned);
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct))
            .ShouldBe(before with { Casting = true, OnGlobalCooldown = true });

        var moved = turned with { X = turned.X + 12 };
        await scenario.Movement.SendPositionAsync(moved, ct);
        await ExpectCancellationAsync(scenario.Client, entry.Identity.Oid, oid, AbilityFailure.Interrupted, ct);
        // Cancellation can be dispatched before the handler enqueues the position change.
        await scenario.Client.PingAsync(ct);
        var player = await scenario.World.ReadPlayerAsync(ct);
        player.Position.ShouldBe(moved);
        player.TargetOid.ShouldBe(oid);
        player.IsAttacking.ShouldBeFalse();
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct)).ShouldBe(before);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(hp);
    }

    [Fact]
    public async Task Cast_OneApShortRejectsWithoutDamageCostOrCooldown()
    {
        var ct = TestContext.Current.CancellationToken;
        const byte cost = 251;
        await using var scenario = await GameScenario.CreateAsync(ct, CreateData(boltApCost: cost));
        var (entry, oid, hp, before) = await PrepareBoltAsync(scenario, ct, distance: 600);
        before.ActionPoints.ShouldBe(cost - 1);
        await CheckRejectedBoltAsync(scenario, entry.Identity.Oid, oid, hp, before, AbilityFailure.NotEnoughAp, ct);
    }

    [Fact]
    public async Task Cast_SelectedMeleeCorpseRejectsWithoutCostDamageOrAnotherDeath()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var (entry, oid, hp, _) = await PrepareBoltAsync(scenario, ct, distance: 60, maxHealth: 1);
        var caster = entry.Identity.Oid;
        // Kill with melee so Training Bolt is still available against the selected corpse.
        await scenario.Combat.ToggleAutoAttackAsync(ct);
        var swing = await MeleeAssertions.WaitForHitAsync(scenario, caster, entry.Player.Position, oid, (hp, hp), ct);
        swing.Death.ShouldNotBeNull().ObjectId.ShouldBe(oid);
        swing.Hit.Health.ShouldBe(0u);
        await MeleeAssertions.WaitForAttackToStopAsync(scenario, oid, ct);
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);

        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(0u);
        var before = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        before.ActionPoints.ShouldBeGreaterThanOrEqualTo((int)TrainingBolt.ApCost);
        await CheckRejectedBoltAsync(scenario, caster, oid, 0, before, AbilityFailure.TargetDead, ct);
    }

    private static async Task CheckRejectedBoltAsync(GameScenario scenario, ushort caster, ushort oid,
        uint hp, AbilitySnapshot before, AbilityFailure reason, CancellationToken ct)
    {
        before.Casting.ShouldBeFalse();
        before.OnGlobalCooldown.ShouldBeFalse();
        before.OnCooldown.ShouldBeFalse();

        await scenario.Abilities.CastAsync(TrainingBolt.Entry, Sequence, ct);
        await ExpectCancellationAsync(scenario.Client, caster, oid, reason, ct);
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct)).ShouldBe(before);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(hp);
        var player = await scenario.World.ReadPlayerAsync(ct);
        player.TargetOid.ShouldBe(oid);
        player.IsAttacking.ShouldBeFalse();
        player.AttackTargetOid.ShouldBeNull();
        await scenario.Client.PingAsync(ct);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(250)] // Exactly enough AP; the cast should leave zero.
    public async Task Cast_DamagesSelectedEnemyAndConsumesApOnce(byte cost)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct, CreateData(boltApCost: cost));
        var (entry, oid, hp, before) = await StartBoltAsync(scenario, ct);
        before.ActionPoints.ShouldBe(250);
        var remaining = await ExpectBoltDamageAsync(scenario.Client, entry.Identity.Oid, oid, hp, ct);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(remaining);
        await CheckBoltCostAsync(scenario, before, ct, cost);
    }

    private static async Task<AbilitySnapshot> CheckBoltCostAsync(GameScenario scenario, AbilitySnapshot before,
        CancellationToken ct, byte? cost = null)
    {
        var after = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        after.ActionPoints.ShouldBe(before.ActionPoints - (cost ?? TrainingBolt.ApCost));
        after.Casting.ShouldBeFalse();
        after.OnCooldown.ShouldBeTrue();
        return after;
    }

    private static async Task<AbilitySnapshot> WaitForCooldownsAsync(GameScenario scenario, CancellationToken ct,
        bool includeAbility)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        AbilitySnapshot state;
        do
        {
            state = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, deadline.Token);
        } while (state.OnGlobalCooldown || (includeAbility && state.OnCooldown));
        return state;
    }

    [Fact]
    public async Task Cast_AbilityCooldownRejectsRecastWithoutCostDamageOrTimerReset()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var (entry, oid, hp, before) = await StartBoltAsync(scenario, ct);
        var caster = entry.Identity.Oid;
        var remaining = await ExpectBoltDamageAsync(scenario.Client, caster, oid, hp, ct);
        var state = await scenario.Client.WaitForObjectStateAsync(ct);
        state.Oid.ShouldBe(oid);
        state.PctHealth.ShouldBe((byte)(100 * remaining / hp));

        // Both cooldowns return the same failure code. Isolate the ability timer.
        var beforeRetry = await WaitForCooldownsAsync(scenario, ct, includeAbility: false);
        beforeRetry.OnCooldown.ShouldBeTrue();
        beforeRetry.Casting.ShouldBeFalse();
        beforeRetry.ActionPoints.ShouldBe(before.ActionPoints - TrainingBolt.ApCost);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(remaining);

        const byte retry = Sequence + 1;
        await scenario.Abilities.CastAsync(TrainingBolt.Entry, retry, ct);
        await ExpectCancellationAsync(scenario.Client, caster, oid, AbilityFailure.Cooldown, ct, retry);
        // Equality includes the absolute expiry tick: rejection must not restart the timer.
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct)).ShouldBe(beforeRetry);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(remaining);
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);
    }

    [Fact]
    public async Task Cast_AfterCooldownExpiryChargesAndDamagesAgainWithNewDeadline()
    {
        const ushort cooldownMs = 2000;
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct, CreateData(boltCooldownMs: cooldownMs));
        // Give each hit a distinct percentage on the wire: 100% -> 90% -> 80%.
        var (entry, oid, maximum, before) = await StartBoltAsync(scenario, ct, maxHealth: 1000);
        var caster = entry.Identity.Oid;

        async Task<uint> FinishBoltAsync(uint hp, byte sequence)
        {
            var remaining = await ExpectBoltDamageAsync(scenario.Client, caster, oid, hp, ct,
                sequence, maximum, cooldownMs);
            var state = await scenario.Client.WaitForObjectStateAsync(ct);
            state.Oid.ShouldBe(oid);
            state.PctHealth.ShouldBe((byte)(100 * remaining / maximum));
            (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(remaining);
            return remaining;
        }

        var firstHp = await FinishBoltAsync(maximum, Sequence);
        var first = await CheckBoltCostAsync(scenario, before, ct);
        var ready = await WaitForCooldownsAsync(scenario, ct, includeAbility: true);
        ready.ActionPoints.ShouldBe(first.ActionPoints);
        const byte recast = Sequence + 1;
        await BeginBoltAsync(scenario, caster, oid, recast, ct);
        await FinishBoltAsync(firstHp, recast);
        var second = await CheckBoltCostAsync(scenario, ready, ct);
        second.CooldownExpiry.ShouldBeGreaterThan(first.CooldownExpiry);
    }

    [Fact]
    public async Task Cast_InMeleeReachStartsAutoAttackAndReportsEachHitInOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var (entry, oid, hp, _) = await StartBoltAsync(scenario, ct, distance: 60);
        var caster = entry.Identity.Oid;

        var remaining = await ExpectBoltDamageAsync(scenario.Client, caster, oid, hp, ct);
        // No attack toggle. Ability damage starts melee, potentially in this same tick.
        var swing = await MeleeAssertions.WaitForHitAsync(scenario, caster, entry.Player.Position,
            oid, (remaining, hp), ct);
        swing.Region.After.ShouldBe(remaining - swing.Region.Damage);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(swing.Region.After);
        var player = await scenario.World.ReadPlayerAsync(ct);
        player.IsAttacking.ShouldBeTrue();
        player.TargetOid.ShouldBe(oid);
        player.AttackTargetOid.ShouldBe(oid);
    }

    [Theory]
    [InlineData(1u)]   // Overkill
    [InlineData(100u)] // Exact lethal damage
    public async Task Cast_LethalBoltInMeleeReachAnnouncesDeathOnceWithoutFollowUpSwing(uint maxHealth)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var (entry, oid, hp, before) = await StartBoltAsync(scenario, ct, distance: 60, maxHealth: maxHealth);
        hp.ShouldBe(maxHealth);
        (await ExpectBoltDamageAsync(scenario.Client, entry.Identity.Oid, oid, hp, ct)).ShouldBe(0u);
        // Ability damage marks the target dirty for the region's end-of-tick broadcast.
        var corpse = await scenario.Client.WaitForObjectStateAsync(ct);
        corpse.Oid.ShouldBe(oid);
        corpse.PctHealth.ShouldBe((byte)0);
        await CheckBoltCostAsync(scenario, before, ct);

        var player = await scenario.World.ReadPlayerAsync(ct);
        player.IsAttacking.ShouldBeFalse();
        player.AttackTargetOid.ShouldBeNull();
        player.TargetOid.ShouldBe(oid);
        player.VisibleOids.ShouldContain(oid);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(0u);

        // Keep the corpse in reach. A duplicate death or even a defended swing fails the pong exchange.
        await scenario.World.WaitPastMeleeIntervalAsync(ct);
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);
    }

    private static async Task<uint> ExpectBoltDamageAsync(ScenarioClient client, ushort caster, ushort oid,
        uint hp, CancellationToken ct, byte sequence = Sequence, uint? maximum = null, ushort? cooldownMs = null)
    {
        const uint damage = 100;
        CheckCast(await client.ExpectAsync<UseAbilityResponse>(Opcodes.F_USE_ABILITY, ct), caster, oid, 2, sequence);
        if (hp <= damage)
        {
            var death = await client.ExpectAsync<ObjectDeathResponse>(Opcodes.F_OBJECT_DEATH, ct);
            death.ObjectId.ShouldBe(oid);
        }

        var effect = await client.ExpectAsync<CastPlayerEffectResponse>(Opcodes.F_CAST_PLAYER_EFFECT, ct);
        effect.AbilityId.ShouldBe(TrainingBolt.Entry);
        effect.CasterId.ShouldBe(caster);
        effect.TargetId.ShouldBe(oid);
        effect.Event.ShouldBe(CombatEvent.Hit);
        effect.DamageAmount.ShouldBe(-(int)damage);
        var hit = await client.ExpectAsync<HitPlayerResponse>(Opcodes.F_HIT_PLAYER, ct);
        hit.CasterOid.ShouldBe(caster);
        hit.TargetOid.ShouldBe(oid);
        hit.Health.ShouldBe(hp - Math.Min(hp, damage));
        hit.PctHealth.ShouldBe((byte)(100 * hit.Health / (maximum ?? hp)));
        var cooldown = await client.WaitForCooldownAsync(ct);
        cooldown.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        cooldown.CooldownMs.ShouldBe((uint)(cooldownMs ?? TrainingBolt.Cooldown));

        return hit.Health;
    }

    [Fact]
    public async Task Cast_BeforeFirstSelectionIsIgnored()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var before = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        entry.Player.TargetOid.ShouldBeNull();
        await scenario.Abilities.CastAsync(TrainingBolt.Entry, Sequence, ct);
        // Null selection returns in CombatService. Bound silence by handler order and a region read.
        await scenario.Client.PingAsync(ct);
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct)).ShouldBe(before);
    }

    [Theory]
    [InlineData(true, AbilityFailure.InvalidTarget)]
    [InlineData(false, AbilityFailure.OutOfRange)]
    public async Task Cast_ClearedOrDistantTargetIsRejected(bool clear, AbilityFailure reason)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y - 2400 }, ct);
        var enemy = await scenario.Client.WaitForCreatureAsync(ct);
        (await scenario.Targets.SelectEnemyAsync(enemy, ct)).TargetOid.ShouldBe(oid);
        if (clear)
            (await scenario.Targets.ClearAsync(ct)).TargetOid.ShouldBe((ushort)0);

        var hp = await scenario.World.ReadHealthAsync(oid, ct);
        var before = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        await scenario.Abilities.CastAsync(TrainingBolt.Entry, Sequence, ct);
        await ExpectCancellationAsync(scenario.Client, entry.Identity.Oid, clear ? (ushort)0 : oid, reason, ct);
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct)).ShouldBe(before);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(hp);
    }

    private static async Task ExpectCancellationAsync(ScenarioClient client, ushort caster, ushort target,
        AbilityFailure reason, CancellationToken ct, byte sequence = Sequence)
    {
        var cancelled = await client.ExpectAsync<UseAbilityResponse>(Opcodes.F_USE_ABILITY, ct);
        CheckCast(cancelled, caster, target, 0, sequence);
        cancelled.FailCode.ShouldBe((ushort)reason);
        var release = await client.ExpectAsync<CastCompletionResponse>(Opcodes.F_UPDATE_STATE, ct);
        release.StateOpcode.ShouldBe((byte)0x1B);
        release.ObjectId.ShouldBe(caster);
        release.AbilityEntry.ShouldBe(TrainingBolt.Entry);
    }

    private static void CheckCast(UseAbilityResponse cast, ushort caster, ushort target, byte state,
        byte sequence = Sequence)
    {
        cast.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        cast.CasterOid.ShouldBe(caster);
        cast.TargetOid.ShouldBe(target);
        cast.EffectId.ShouldBe(TrainingBolt.EffectId);
        cast.CastSequence.ShouldBe(sequence);
        cast.State.ShouldBe(state);
    }
}
