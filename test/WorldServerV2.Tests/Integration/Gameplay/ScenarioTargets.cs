using System.Buffers.Binary;
using Core.Domain.ValueObjects;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

internal sealed class ScenarioTargets(ScenarioClient client)
{
    public Task<TargetAcknowledgement> SelectEnemyAsync(VisibleCreature creature, CancellationToken ct,
        bool allowCombatUpdates = false) =>
        ChangeAsync(creature.Oid, TargetType.Enemy, ct, allowCombatUpdates);

    public Task<TargetAcknowledgement> ClearAsync(CancellationToken ct) =>
        ChangeAsync(0, TargetType.None, ct);

    private async Task<TargetAcknowledgement> ChangeAsync(ushort oid, TargetType type, CancellationToken ct,
        bool allowCombatUpdates = false)
    {
        await client.SendAsync(Opcodes.F_PLAYER_INFO, new PlayerInfoRequest { Oid = oid, TargetType = type }, ct);
        var response = await client.ExpectAsync(Opcodes.F_SET_TARGET, ct, allowCombatUpdates);
        if (response.Length != 6)
            throw new InvalidDataException($"Expected 6 bytes in F_SET_TARGET, received {response.Length}.");
        // Keep the flags opaque until their effects on the original client are confirmed.
        return new TargetAcknowledgement(BinaryPrimitives.ReadUInt16BigEndian(response),
            BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(2)));
    }
}

internal sealed record TargetAcknowledgement(ushort TargetOid, ushort PlayerOid);
