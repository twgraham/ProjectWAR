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
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        // Heading 2048 faces decreasing Y. The unarmed fixture has no offhand or ranged weapon.
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y - 60 }, ct);
        var enemy = await scenario.Client.WaitForCreatureAsync(ct);
        (await scenario.Targets.SelectEnemyAsync(enemy, ct)).TargetOid.ShouldBe(oid);
        var before = await scenario.World.ReadHealthAsync(oid, ct);
        await scenario.Combat.ToggleAutoAttackAsync(ct);

        // Let the real attack timer run through any parries. Never retry a malformed exchange.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        while (true)
        {
            var (animation, effect, hit, region) = await scenario.Combat.WaitForSwingAsync(deadline.Token);
            region.Caster.ShouldBe(entry.Identity.Oid);
            region.Target.ShouldBe(oid);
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
            before.ShouldBe(region.Maximum);
            region.After.ShouldBeGreaterThan((uint)ushort.MaxValue);
            if (region.Defended)
            {
                effect.Event.ShouldBe(CombatEvent.Parry);
                effect.DamageAmount.ShouldBe(0);
                region.Damage.ShouldBe(0u);
                region.After.ShouldBe(before);
                continue;
            }

            effect.Event.ShouldBe(region.Critical ? CombatEvent.Critical : CombatEvent.Hit);
            region.Damage.ShouldBeGreaterThan(0u);
            region.After.ShouldBe(before - region.Damage);
            effect.DamageAmount.ShouldBe(-(int)region.Damage);
            break;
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
