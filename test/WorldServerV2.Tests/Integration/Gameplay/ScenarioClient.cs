using System.Buffers;
using System.Buffers.Binary;
using Core.Infrastructure.Network;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

/// <summary>Sequential observations from the simulated peer. Unexpected packets fail the exchange.</summary>
internal sealed class ScenarioClient(GameClientSimulator client, IPacketSerializer codec)
{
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

    internal async Task PingAsync(CancellationToken ct)
    {
        await SendAsync(Opcodes.F_PING, new PingRequest(), ct);
        await ExpectAsync(Opcodes.S_PONG, ct);
    }

    internal async Task<T> ExpectAsync<T>(Opcodes expected, CancellationToken ct) =>
        codec.Deserialize<T>(await ExpectAsync(expected, ct));

    internal async Task<UseAbilityResponse> WaitForSwingAsync(CancellationToken ct)
    {
        // Combat state notifications can arrive between consecutive swings.
        while (true)
        {
            var (opcode, payload) = await client.ReadResponseAsync(ct);
            if (opcode == (byte)Opcodes.F_USE_ABILITY)
                return codec.Deserialize<UseAbilityResponse>(payload);
            if (opcode != (byte)Opcodes.F_UPDATE_STATE || payload.Length < 4 || payload[2] != 0x1A)
                throw new InvalidDataException($"Expected an auto-attack swing, received {(Opcodes)opcode}.");
        }
    }

    internal async Task<byte[]> ExpectAsync(Opcodes expected, CancellationToken ct)
    {
        try
        {
            var (opcode, payload) = await client.ReadResponseAsync(ct);
            if ((Opcodes)opcode != expected)
                throw new InvalidDataException($"Expected {expected}, received {(Opcodes)opcode}.");
            return payload;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {expected}.", ex);
        }
    }
}

internal sealed record VisibleCreature(ushort Oid, uint X, uint Y, ushort ModelId, byte Level,
    StationaryObjectStateResponse State);
