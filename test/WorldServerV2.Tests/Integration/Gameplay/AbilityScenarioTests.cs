using Core.GameWorld.Combat.Abilities;
using Shouldly;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;
using static WorldServerV2.Tests.Integration.Gameplay.ScenarioWorld;

namespace WorldServerV2.Tests.Integration.Gameplay;

public sealed class AbilityScenarioTests
{
    private const byte Sequence = 7;

    [Fact]
    public async Task Cast_DamagesSelectedEnemyAndConsumesApOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        // Inside bolt range but outside melee reach: damage starts auto-attack.
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y - 600 }, ct);
        var client = scenario.Client;
        var enemy = await client.WaitForCreatureAsync(ct);
        (await scenario.Targets.SelectEnemyAsync(enemy, ct)).TargetOid.ShouldBe(oid);
        var hp = await scenario.World.ReadHealthAsync(oid, ct);
        var before = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        await scenario.Abilities.CastAsync(TrainingBolt.Entry, Sequence, ct);

        var timer = await client.ExpectAsync<CastBarTimerResponse>(Opcodes.F_SET_ABILITY_TIMER, ct);
        timer.TimerType.ShouldBe((byte)1);
        timer.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        timer.CastSequence.ShouldBe(Sequence);
        timer.Duration.ShouldBe(TrainingBolt.CastTime);
        var start = await client.ExpectAsync<UseAbilityResponse>(Opcodes.F_USE_ABILITY, ct);
        CheckCast(start, entry.Identity.Oid, oid, 1);
        start.CastTime.ShouldBe((uint)timer.Duration);
        CheckCast(await client.ExpectAsync<UseAbilityResponse>(Opcodes.F_USE_ABILITY, ct), entry.Identity.Oid, oid, 2);

        var effect = await client.ExpectAsync<CastPlayerEffectResponse>(Opcodes.F_CAST_PLAYER_EFFECT, ct);
        effect.AbilityId.ShouldBe(TrainingBolt.Entry);
        effect.CasterId.ShouldBe(entry.Identity.Oid);
        effect.TargetId.ShouldBe(oid);
        effect.Event.ShouldBe(CombatEvent.Hit);
        effect.DamageAmount.ShouldBe(-100);
        var hit = await client.ExpectAsync<HitPlayerResponse>(Opcodes.F_HIT_PLAYER, ct);
        hit.CasterOid.ShouldBe(entry.Identity.Oid);
        hit.TargetOid.ShouldBe(oid);
        hit.Health.ShouldBe(hp - 100);
        hit.PctHealth.ShouldBe((byte)(100 * hit.Health / hp));
        var cooldown = await client.WaitForCooldownAsync(ct);
        cooldown.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        cooldown.CooldownMs.ShouldBe((uint)TrainingBolt.Cooldown);

        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(hit.Health);
        var after = await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct);
        after.ActionPoints.ShouldBe(before.ActionPoints - TrainingBolt.ApCost);
        after.Casting.ShouldBeFalse();
        after.OnCooldown.ShouldBeTrue();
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
        var cancelled = await scenario.Client.ExpectAsync<UseAbilityResponse>(Opcodes.F_USE_ABILITY, ct);
        CheckCast(cancelled, entry.Identity.Oid, clear ? (ushort)0 : oid, 0);
        cancelled.FailCode.ShouldBe((ushort)reason);
        var release = await scenario.Client.ExpectAsync<CastCompletionResponse>(Opcodes.F_UPDATE_STATE, ct);
        release.StateOpcode.ShouldBe((byte)0x1B);
        release.ObjectId.ShouldBe(entry.Identity.Oid);
        release.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        (await scenario.World.ReadAbilityAsync(TrainingBolt.Entry, ct)).ShouldBe(before);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBe(hp);
    }

    private static void CheckCast(UseAbilityResponse cast, ushort caster, ushort target, byte state)
    {
        cast.AbilityEntry.ShouldBe(TrainingBolt.Entry);
        cast.CasterOid.ShouldBe(caster);
        cast.TargetOid.ShouldBe(target);
        cast.EffectId.ShouldBe(TrainingBolt.EffectId);
        cast.CastSequence.ShouldBe(Sequence);
        cast.State.ShouldBe(state);
    }
}
