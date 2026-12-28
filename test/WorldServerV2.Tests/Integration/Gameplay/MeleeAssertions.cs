using Core.GameWorld.Entities;
using Shouldly;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

internal static class MeleeAssertions
{
    internal static async Task WaitForAttackToStopAsync(GameScenario scenario, ushort target, CancellationToken ct)
    {
        // The component checks for a dead target when the next swing is due.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        PlayerSnapshot stopped;
        do
        {
            stopped = await scenario.World.ReadPlayerAsync(deadline.Token);
        } while (stopped.IsAttacking);
        stopped.AttackTargetOid.ShouldBeNull();
        stopped.TargetOid.ShouldBe(target);
        stopped.VisibleOids.ShouldContain(target);
    }

    internal static async Task<ObservedSwing> WaitForHitAsync(GameScenario scenario, ushort caster,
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
}
