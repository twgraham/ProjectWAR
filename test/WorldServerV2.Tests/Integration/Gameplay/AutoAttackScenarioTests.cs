using Core.GameWorld.Entities;
using Shouldly;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

public sealed class AutoAttackScenarioTests
{
    [Fact]
    public async Task MeleeSwing_ReportsDamageAndFullRemainingHealth()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var swing = await AttackUntilHitAsync(scenario, ct);
        swing.Death.ShouldBeNull();
        swing.Region.After.ShouldBeGreaterThan((uint)ushort.MaxValue);
        swing.Region.After.ShouldBe(swing.Region.Maximum - swing.Region.Damage);
    }

    [Fact]
    public async Task Overkill_AnnouncesDeathOnceAndStopsAttacking()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var swing = await AttackUntilHitAsync(scenario, ct, maxHealth: 1);
        var oid = swing.Region.Target;
        swing.Death.ShouldNotBeNull().ObjectId.ShouldBe(oid);
        swing.Region.Maximum.ShouldBe(1u);
        swing.Region.Damage.ShouldBeGreaterThan(swing.Region.Maximum);
        swing.Region.After.ShouldBe(0u);
        swing.Hit.Health.ShouldBe(0u);
        swing.Hit.PctHealth.ShouldBe((byte)0);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(0u);

        // The component checks for a dead target when the next swing is due.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        PlayerSnapshot stopped;
        do
        {
            stopped = await scenario.World.ReadPlayerAsync(deadline.Token);
        } while (stopped.IsAttacking);
        stopped.AttackTargetOid.ShouldBeNull();
        stopped.TargetOid.ShouldBe(oid);

        // A new toggle cannot restart against the corpse. A duplicate death or
        // another swing queued before the pong also fails this exchange.
        await scenario.Combat.ToggleAutoAttackAsync(ct);
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);
        var retry = await scenario.World.ReadPlayerAsync(ct);
        retry.IsAttacking.ShouldBeFalse();
        retry.AttackTargetOid.ShouldBeNull();
    }

    [Fact]
    public async Task LethalSwing_RemovesCreatureAndRespawnsAtFullHealth()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var swing = await AttackUntilHitAsync(scenario, ct, maxHealth: 1, respawnDelayMs: 500);
        swing.Death.ShouldNotBeNull().ObjectId.ShouldBe(swing.Region.Target);
        (await scenario.Client.WaitForRemovalAsync(ct)).ShouldBe(swing.Region.Target);

        var replacement = await scenario.Client.WaitForCreatureAsync(ct);
        replacement.State.PctHealth.ShouldBe((byte)100);
        // The initial one-HP cap is fixture setup, not part of the descriptor.
        (await scenario.World.ReadHealthAsync(replacement.Oid, ct)).ShouldBeGreaterThan((uint)ushort.MaxValue);
        var player = await scenario.World.ReadPlayerAsync(ct);
        player.VisibleOids.ShouldContain(replacement.Oid);
        player.TargetOid.ShouldBeNull();
        player.IsAttacking.ShouldBeFalse();
        player.AttackTargetOid.ShouldBeNull();
        (await scenario.Targets.SelectEnemyAsync(replacement, ct)).TargetOid.ShouldBe(replacement.Oid);
    }

    [Fact]
    public async Task Movement_MeleePausesOutOfReachAndResumesWithoutRetoggling()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var start = entry.Player.Position;
        var dummy = start with { Y = start.Y - 600 };
        var close = start with { Y = dummy.Y + 60 };
        var oid = await scenario.World.SpawnTrainingDummyAsync(dummy, ct);
        var enemy = await scenario.Client.WaitForCreatureAsync(ct);
        (await scenario.Targets.SelectEnemyAsync(enemy, ct)).TargetOid.ShouldBe(oid);
        var maximum = await scenario.World.ReadHealthAsync(oid, ct);

        await scenario.Combat.ToggleAutoAttackAsync(ct);
        await scenario.Client.PingAsync(ct);
        var enabled = await scenario.World.ReadPlayerAsync(ct);
        enabled.IsAttacking.ShouldBeTrue();
        enabled.AttackTargetOid.ShouldBe(oid);

        async Task<uint> ApproachAndHitAsync(uint before)
        {
            await scenario.Movement.SendPositionAsync(close, ct);
            var swing = await WaitForHitAsync(scenario, entry.Identity.Oid, close, oid, (before, maximum), ct);
            swing.Region.After.ShouldBe(before - swing.Region.Damage);
            return swing.Region.After;
        }

        var remaining = await ApproachAndHitAsync(maximum);
        await CheckMeleePauseAsync(scenario, start, oid, remaining, ct);
        var after = await ApproachAndHitAsync(remaining);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(after);
    }

    [Fact]
    public async Task Facing_TurningAwayPausesMeleeAndTurningBackResumesWithoutRetoggling()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var first = (await AttackUntilHitAsync(scenario, ct)).Region;
        // The dummy stays 60 units toward decreasing Y. Only the heading changes.
        var facing = first.CasterPosition;
        facing.Heading.ShouldBe((ushort)2048);
        await CheckMeleePauseAsync(scenario, facing with { Heading = 0 }, first.Target, first.After, ct);

        await scenario.Movement.SendPositionAsync(facing, ct);
        var resumed = await WaitForHitAsync(scenario, first.Caster, facing, first.Target,
            (first.After, first.Maximum), ct);
        resumed.Region.After.ShouldBe(first.After - resumed.Region.Damage);
        (await scenario.World.ReadHealthAsync(first.Target, ct)).ShouldBe(resumed.Region.After);
    }

    [Fact]
    public async Task SwitchingEnemies_StopsMeleeUntilTheNextToggleHitsOnlyTheNewTarget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        var caster = entry.Identity.Oid;

        // Both enemies stay in reach and in the front arc throughout the exchange.
        async Task<VisibleCreature> SpawnAsync(int offset)
        {
            var position = player with { X = player.X + offset, Y = player.Y - 48 };
            var oid = await scenario.World.SpawnTrainingDummyAsync(position, ct);
            var enemy = await scenario.Client.WaitForCreatureAsync(ct);
            enemy.Oid.ShouldBe(oid);
            return enemy;
        }

        var first = await SpawnAsync(-24);
        var second = await SpawnAsync(24);
        second.Oid.ShouldNotBe(first.Oid);
        var firstHp = await scenario.World.ReadHealthAsync(first.Oid, ct);
        var secondHp = await scenario.World.ReadHealthAsync(second.Oid, ct);
        (await scenario.Targets.SelectEnemyAsync(first, ct)).TargetOid.ShouldBe(first.Oid);
        await scenario.Combat.ToggleAutoAttackAsync(ct);
        var hit = await WaitForHitAsync(scenario, caster, player, first.Oid, (firstHp, firstHp), ct);
        hit.Region.After.ShouldBe(firstHp - hit.Region.Damage);
        var active = await scenario.World.ReadPlayerAsync(ct);
        active.IsAttacking.ShouldBeTrue();
        active.AttackTargetOid.ShouldBe(first.Oid);

        var switched = await scenario.Targets.SelectEnemyAsync(second, ct, allowCombatUpdates: true);
        switched.PlayerOid.ShouldBe(caster);
        switched.TargetOid.ShouldBe(second.Oid);
        // F_SET_TARGET follows enqueueing StopAutoAttackAction; read its result on the region.
        var stopped = await scenario.World.ReadPlayerAsync(ct);
        stopped.TargetOid.ShouldBe(second.Oid);
        stopped.IsAttacking.ShouldBeFalse();
        stopped.AttackTargetOid.ShouldBeNull();

        await scenario.World.WaitPastMeleeIntervalAsync(ct);
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);
        (await scenario.World.ReadHealthAsync(first.Oid, ct)).ShouldBe(hit.Region.After);
        (await scenario.World.ReadHealthAsync(second.Oid, ct)).ShouldBe(secondHp);

        await scenario.Combat.ToggleAutoAttackAsync(ct);
        var next = await WaitForHitAsync(scenario, caster, player, second.Oid, (secondHp, secondHp), ct);
        next.Region.After.ShouldBe(secondHp - next.Region.Damage);
        (await scenario.World.ReadHealthAsync(second.Oid, ct)).ShouldBe(next.Region.After);
        (await scenario.World.ReadHealthAsync(first.Oid, ct)).ShouldBe(hit.Region.After);
    }

    private static async Task CheckMeleePauseAsync(GameScenario scenario, WorldPosition position,
        ushort oid, uint remaining, CancellationToken ct)
    {
        await scenario.Movement.SendPositionAsync(position, ct);
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);
        var away = await scenario.World.ReadPlayerAsync(ct);
        away.Position.ShouldBe(position);
        away.VisibleOids.ShouldContain(oid);

        await scenario.World.WaitPastMeleeIntervalAsync(ct);
        // A parry also sends a swing, so unchanged health alone cannot prove silence.
        await scenario.Client.PingAsync(ct, allowCombatUpdates: true);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(remaining);
        var waiting = await scenario.World.ReadPlayerAsync(ct);
        waiting.Position.ShouldBe(position);
        waiting.IsAttacking.ShouldBeTrue();
        waiting.TargetOid.ShouldBe(oid);
        waiting.AttackTargetOid.ShouldBe(oid);
    }

    private static async Task<ObservedSwing> AttackUntilHitAsync(GameScenario scenario, CancellationToken ct,
        uint? maxHealth = null, uint respawnDelayMs = 0)
    {
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        // Heading 2048 faces decreasing Y. The unarmed fixture has no offhand or ranged weapon.
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y - 60 }, ct, maxHealth, respawnDelayMs);
        var enemy = await scenario.Client.WaitForCreatureAsync(ct);
        (await scenario.Targets.SelectEnemyAsync(enemy, ct)).TargetOid.ShouldBe(oid);
        var before = await scenario.World.ReadHealthAsync(oid, ct);
        await scenario.Combat.ToggleAutoAttackAsync(ct);
        return await WaitForHitAsync(scenario, entry.Identity.Oid, player, oid, (before, before), ct);
    }

    private static async Task<ObservedSwing> WaitForHitAsync(GameScenario scenario, ushort caster,
        WorldPosition position, ushort oid, (uint Current, uint Maximum) health, CancellationToken ct)
    {
        // Let the real attack timer run through any parries. Never retry a malformed exchange.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        while (true)
        {
            var swing = await scenario.Combat.WaitForSwingAsync(deadline.Token);
            var (animation, effect, hit, region, _) = swing;
            region.Caster.ShouldBe(caster);
            region.CasterPosition.ShouldBe(position);
            region.Target.ShouldBe(oid);
            region.Maximum.ShouldBe(health.Maximum);
            animation.AbilityEntry.ShouldBe((ushort)0);
            animation.State.ShouldBe((byte)2);
            animation.CasterOid.ShouldBe(region.Caster);
            animation.TargetOid.ShouldBe(region.Target);
            effect.AbilityId.ShouldBe((ushort)0);
            effect.CasterId.ShouldBe(region.Caster);
            effect.TargetId.ShouldBe(region.Target);
            hit.CasterOid.ShouldBe(region.Caster);
            hit.TargetOid.ShouldBe(region.Target);
            hit.Health.ShouldBe(region.After);
            hit.PctHealth.ShouldBe((byte)(100 * region.After / region.Maximum));
            if (region.Defended)
            {
                swing.Death.ShouldBeNull();
                effect.Event.ShouldBe(CombatEvent.Parry);
                effect.DamageAmount.ShouldBe(0);
                region.Damage.ShouldBe(0u);
                region.After.ShouldBe(health.Current);
                continue;
            }

            effect.Event.ShouldBe(region.Critical ? CombatEvent.Critical : CombatEvent.Hit);
            region.Damage.ShouldBeGreaterThan(0u);
            effect.DamageAmount.ShouldBe(-(int)region.Damage);
            return swing;
        }
    }

    [Fact]
    public async Task Toggle_RequiresTargetAndStopsWithoutClearingSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var player = (await scenario.LoginAsync(ct)).Player.Position;

        async Task<PlayerSnapshot> ToggleAsync()
        {
            await scenario.Combat.ToggleAutoAttackAsync(ct);
            // The pong follows dispatch, so the snapshot runs after the queued toggle.
            await scenario.Client.PingAsync(ct);
            return await scenario.World.ReadPlayerAsync(ct);
        }

        var untargeted = await ToggleAsync();
        untargeted.IsAttacking.ShouldBeFalse();
        untargeted.AttackTargetOid.ShouldBeNull();

        // Visible but out of melee reach, so no swing competes with the pong.
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y - 600 }, ct);
        var enemy = await scenario.Client.WaitForCreatureAsync(ct);
        await scenario.Targets.SelectEnemyAsync(enemy, ct);
        var started = await ToggleAsync();
        started.IsAttacking.ShouldBeTrue();
        started.AttackTargetOid.ShouldBe(oid);
        var stopped = await ToggleAsync();
        stopped.IsAttacking.ShouldBeFalse();
        stopped.AttackTargetOid.ShouldBeNull();
        stopped.TargetOid.ShouldBe(oid);

        (await ToggleAsync()).IsAttacking.ShouldBeTrue();
        await scenario.Targets.ClearAsync(ct);
        var cleared = await scenario.World.ReadPlayerAsync(ct);
        cleared.IsAttacking.ShouldBeFalse();
        cleared.AttackTargetOid.ShouldBeNull();
        cleared.TargetOid.ShouldBe((ushort)0);
    }
}
