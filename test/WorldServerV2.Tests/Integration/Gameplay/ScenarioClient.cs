using System.Buffers;
using System.Buffers.Binary;
using Core.Infrastructure.Network;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

/// <summary>Sequential observations from the simulated peer. Unexpected packets fail the exchange.</summary>
internal sealed class ScenarioClient(GameClientSimulator client, IPacketSerializer codec)
{
    public async Task<ushort> WaitForRemovalAsync(CancellationToken ct) =>
        codec.Deserialize<RemovePlayerResponse>(
            await ExpectAsync(Opcodes.F_REMOVE_PLAYER, ct, allowCombatUpdates: true)).Oid;

    public async Task<CooldownTimerResponse> WaitForCooldownAsync(CancellationToken ct) =>
        codec.Deserialize<CooldownTimerResponse>(
            await ExpectAsync(Opcodes.F_SET_ABILITY_TIMER, ct, allowCombatUpdates: true));

    public async Task<StationaryObjectStateResponse> WaitForObjectStateAsync(CancellationToken ct) =>
        codec.Deserialize<StationaryObjectStateResponse>(
            await ExpectAsync(Opcodes.F_OBJECT_STATE, ct, allowCombatUpdates: true));

    public async Task<VisibleCreature> WaitForCreatureAsync(CancellationToken ct)
    {
        var create = await ExpectAsync(Opcodes.F_CREATE_MONSTER, ct);
        // Decode only the fixed header. The variable post-name blob has no length prefix.
        if (create.Length < 44)
            throw new InvalidDataException($"Truncated F_CREATE_MONSTER header ({create.Length} bytes).");
        var oid = BinaryPrimitives.ReadUInt16BigEndian(create);
        var state = codec.Deserialize<StationaryObjectStateResponse>(await ExpectAsync(Opcodes.F_OBJECT_STATE, ct));
        if (state.Oid != oid)
            throw new InvalidDataException($"F_CREATE_MONSTER announced OID {oid}, but F_OBJECT_STATE described {state.Oid}.");
        return new VisibleCreature(oid,
            BinaryPrimitives.ReadUInt32BigEndian(create.AsSpan(8)),
            BinaryPrimitives.ReadUInt32BigEndian(create.AsSpan(12)),
            BinaryPrimitives.ReadUInt16BigEndian(create.AsSpan(18)), create[21], state);
    }

    internal Task SendAsync<T>(Opcodes opcode, T request, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>();
        codec.Serialize(buffer, request);
        return client.SendPacketAsync((byte)opcode, buffer.WrittenMemory, ct: ct);
    }

    internal async Task PingAsync(CancellationToken ct, bool allowCombatUpdates = false)
    {
        await SendAsync(Opcodes.F_PING, new PingRequest(), ct);
        await ExpectAsync(Opcodes.S_PONG, ct, allowCombatUpdates);
    }

    internal async Task<T> ExpectAsync<T>(Opcodes expected, CancellationToken ct) =>
        codec.Deserialize<T>(await ExpectAsync(expected, ct));

    internal async Task<UseAbilityResponse> WaitForSwingAsync(CancellationToken ct) =>
        codec.Deserialize<UseAbilityResponse>(await ExpectAsync(Opcodes.F_USE_ABILITY, ct, allowCombatUpdates: true));

    internal async Task<byte[]> ExpectAsync(Opcodes expected, CancellationToken ct, bool allowCombatUpdates = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var (opcode, payload) = await client.ReadResponseAsync(deadline.Token);
                if ((Opcodes)opcode == expected) return payload;
                if (allowCombatUpdates && opcode == (byte)Opcodes.F_UPDATE_STATE && payload.Length >= 4 && payload[2] == 0x1A)
                    continue;
                throw new InvalidDataException($"Expected {expected}, received {(Opcodes)opcode}.");
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {expected}.", ex);
        }
    }
}

internal sealed record VisibleCreature(ushort Oid, uint X, uint Y, ushort ModelId, byte Level,
    StationaryObjectStateResponse State);
