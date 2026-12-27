using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

internal sealed class ScenarioAbilities(ScenarioClient client)
{
    // F_DO_ABILITY uses the current selection; the request carries no target OID.
    public Task CastAsync(ushort entry, byte sequence, CancellationToken ct) =>
        client.SendAsync(Opcodes.F_DO_ABILITY, new DoAbilityRequest
        {
            AbilityId = entry, AbilityGroup = sequence, LineOfSight = 0x80
        }, ct);
}
