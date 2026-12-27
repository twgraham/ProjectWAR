using System.Threading.Channels;
using Core.GameWorld.Entities;
using Core.GameWorld.Events;
using Core.GameWorld.Spatial;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

internal sealed class ScenarioCombat(ScenarioClient client, SwingRecorder recorder)
{
    public Task ToggleAutoAttackAsync(CancellationToken ct) =>
        client.SendAsync(Opcodes.F_SWITCH_ATTACK_MODE, new SwitchAttackModeRequest(), ct);

    public async Task<ObservedSwing> WaitForSwingAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var waitingFor = nameof(Opcodes.F_USE_ABILITY);
        try
        {
            var animation = await client.WaitForSwingAsync(ct);
            waitingFor = nameof(AutoAttackDamageDealt);
            var snapshot = await recorder.Swings.ReadAsync(ct);
            // Health.OnDied emits EntityDied before the component reports damage.
            ObjectDeathResponse? death = null;
            if (snapshot.After == 0)
            {
                waitingFor = nameof(Opcodes.F_OBJECT_DEATH);
                death = await client.ExpectAsync<ObjectDeathResponse>(Opcodes.F_OBJECT_DEATH, ct);
            }
            waitingFor = nameof(Opcodes.F_CAST_PLAYER_EFFECT);
            var effect = await client.ExpectAsync<CastPlayerEffectResponse>(Opcodes.F_CAST_PLAYER_EFFECT, ct);
            waitingFor = nameof(Opcodes.F_HIT_PLAYER);
            var hit = await client.ExpectAsync<HitPlayerResponse>(Opcodes.F_HIT_PLAYER, ct);
            return new ObservedSwing(animation, effect, hit, snapshot, death);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Auto-attack timed out waiting for {waitingFor}.", ex);
        }
    }
}

internal sealed record ObservedSwing(UseAbilityResponse Animation, CastPlayerEffectResponse Effect,
    HitPlayerResponse Hit, SwingSnapshot Region, ObjectDeathResponse? Death);

internal sealed record SwingSnapshot(ushort Caster, ushort Target, uint After, uint Maximum,
    uint Damage, bool Defended, bool Critical, WorldPosition CasterPosition);

/// <summary>One region and one main-hand attacker. Copy values before another tick can change them.</summary>
internal sealed class SwingRecorder : IRegionEventHandler<AutoAttackDamageDealt>
{
    private readonly Channel<SwingSnapshot> _swings = Channel.CreateBounded<SwingSnapshot>(16);

    internal ChannelReader<SwingSnapshot> Swings => _swings.Reader;

    public void Handle(AutoAttackDamageDealt damage)
    {
        var hp = damage.Target.Health;
        var ctx = damage.Context;
        if (!_swings.Writer.TryWrite(new(damage.Caster.ObjectId, damage.Target.ObjectId,
                hp.Current, hp.Max, ctx.FinalDamage, ctx.WasDefended, ctx.WasCritical, damage.Caster.Position)))
            _swings.Writer.TryComplete(new InvalidOperationException("Unconsumed auto-attack observations."));
    }
}
