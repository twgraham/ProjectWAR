using Core.Infrastructure.Network;
using Core.Session;
using Microsoft.Extensions.DependencyInjection;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;
using WorldServerV2.ProtocolVerification;

namespace WorldServerV2.Tests.Integration.ProtocolVerification;

/// <summary>One loopback client per scenario. No account, character, or world login.</summary>
internal sealed class SimulatedScenario : IAsyncDisposable
{
    private readonly GameServerTestHarness _server;
    private readonly GameClientSimulator _client;

    public PlayerPackets Player { get; }

    private SimulatedScenario(GameServerTestHarness server, GameClientSimulator client,
        IGameSession session, ProtocolProbeObserver recorder)
    {
        _server = server;
        _client = client;
        Player = new(session, client, recorder);
    }

    public static async Task<SimulatedScenario> StartAsync(CancellationToken cancellationToken)
    {
        var recorder = new ProtocolProbeObserver();
        var server = await GameServerTestHarness.StartAsync();
        server.Services.GetRequiredService<NetworkManager>().ClientConnected += recorder.Connected;
        var client = new GameClientSimulator();
        try
        {
            await client.ConnectAsync(server.Endpoint, cancellationToken);
            await recorder.WaitForAttachmentAsync(cancellationToken);
            // A new SessionRegistry allocates ID 1 first.
            if (await server.WaitForSessionCountAsync(1) != 1 ||
                server.SessionRegistry.FindBySessionId(1) is not { } session)
                throw new TimeoutException("Loopback client did not acquire its initial session.");

            return new(server, client, session, recorder);
        }
        catch
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        await _server.DisposeAsync();
    }
}

internal sealed record CapturedStats(Guid ConnectionId, long Sequence, byte[] Payload)
{
    public override string ToString() =>
        $"simulated {ConnectionId} S→C #{Sequence} F_PLAYER_STATS (0x46) {Payload.Length} bytes: {Convert.ToHexString(Payload)}";
}

/// <summary>Sequential exchanges only. The simulated peer confirms bytes, not UI state.</summary>
internal sealed class PlayerPackets(IGameSession session, GameClientSimulator client, ProtocolProbeObserver recorder)
{
    public async Task<CapturedStats> SendStatsAsync(PlayerStatsResponse stats, CancellationToken cancellationToken)
    {
        session.SendPlayerStats(stats);
        var (opcode, payload) = await client.ReadResponseAsync(cancellationToken);
        if (opcode != (byte)Opcodes.F_PLAYER_STATS)
            throw new InvalidDataException($"Expected F_PLAYER_STATS, received 0x{opcode:X2}.");

        var write = await recorder.Writes.ReadAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var packet = new CapturedStats(write.Packet.Connection, write.Packet.Sequence, write.Packet.Payload);
        if (!payload.AsSpan().SequenceEqual(packet.Payload))
            throw new InvalidDataException($"{packet}\nTCP peer received: {Convert.ToHexString(payload)}");
        return packet;
    }
}
