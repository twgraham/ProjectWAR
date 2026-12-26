using Core.Infrastructure.Network;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;
using WorldServerV2.ProtocolVerification;
using System.Text.Json;

namespace WorldServerV2.Tests.Integration.ProtocolVerification;

public sealed class LiveProbeTests
{
    [Fact]
    public void Capture_RequiresAllowlistedPayloadAndSuccessfulWrite()
    {
        var probe = new ProtocolProbeObserver();
        foreach (byte opcode in new byte[] { 0x8A, 0x88, 0xE4 })
        {
            byte[] ignored = [0, 1, 27, 1];
            probe.Capture(ignored, opcode, ignored);
            probe.Written(ignored, true);
        }
        probe.Writes.TryRead(out _).ShouldBeFalse();
        byte[] data = [0, 1, 26, 1];
        probe.Capture(data, 0xE4, data);
        data[3] = 0;
        probe.Writes.TryRead(out _).ShouldBeFalse();
        probe.Written(data, true);
        probe.Writes.TryRead(out var write).ShouldBeTrue();
        write!.Packet.Payload[3].ShouldBe((byte)1);
        write.Packet.Sequence.ShouldBe(4);
        probe.Capture(data, 0x46, [2]);
        probe.Written(data, false);
        probe.Written(data, true);
        probe.Writes.TryRead(out _).ShouldBeFalse();
        probe.StopReason.ShouldBe("write-failed");
    }

    [Fact]
    public void PendingOverflow_StopsCaptureAndIgnoresLateWrites()
    {
        var probe = new ProtocolProbeObserver();
        byte[] first = [1];
        probe.Capture(first, 0x46, first);
        for (int i = 0; i < 256; i++)
            probe.Capture(new byte[1], 0x46, [2]);

        probe.StopReason.ShouldBe("pending-overflow");
        probe.Written(first, true);
        probe.Writes.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task EncryptedWrite_ConfirmsOriginalPlaintextOnLoopback()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProtocolProbeObserver();
        await using var harness = await GameServerTestHarness.StartAsync();
        harness.Services.GetRequiredService<NetworkManager>().ClientConnected += probe.Connected;
        await using var client = await harness.ConnectClientAsync(ct);
        (await harness.WaitForSessionCountAsync(1)).ShouldBe(1);
        var connection = await probe.WaitForAttachmentAsync(ct);
        var framer = connection.PacketFramer.ShouldBeOfType<GameServerFramer>();
        framer.SetEncryptionKey(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray());
        harness.SessionRegistry.ActiveSessions.Single().SendHitPlayer(new HitPlayerResponse
        {
            CasterOid = 0x1234, TargetOid = 0x5678, Health = 65536, PctHealth = 65
        });
        var wire = await client.ReadResponseAsync(ct);
        var write = await probe.Writes.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        write.Packet.Opcode.ShouldBe((byte)Opcodes.F_HIT_PLAYER);
        write.Packet.Payload.ShouldBe(Convert.FromHexString("123456780001000041000000"));
        wire.Payload.SequenceEqual(write.Packet.Payload).ShouldBeFalse();
    }

    [Fact]
    public async Task Capture_DrainsConfirmedWritesAndOmitsPlayerInitialization()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "capture.jsonl");
            var observer = new ProtocolProbeObserver();
            await using var harness = await GameServerTestHarness.StartAsync();
            using var writer = new ProtocolProbeWriter(new(file), observer,
                harness.Services.GetRequiredService<NetworkManager>(), NullLogger<ProtocolProbeWriter>.Instance);
            await writer.StartAsync(ct);
            try
            {
                string expectedHex;
                await using (var client = await harness.ConnectClientAsync(ct))
                {
                    (await harness.WaitForSessionCountAsync(1)).ShouldBe(1);
                    await observer.WaitForAttachmentAsync(ct);
                    var session = harness.SessionRegistry.ActiveSessions.Single();
                    session.SendPlayerInitted(new PlayerInittedResponse { Oid = 0x1234, CharacterId = 0xDEADBEEF });
                    session.SendPlayerStats(new PlayerStatsResponse { BattleLevel = 13, BattleLevelWithRenown = 12 });
                    (await client.ReadResponseAsync(ct)).Opcode.ShouldBe((byte)Opcodes.S_PLAYER_INITTED);
                    var stats = await client.ReadResponseAsync(ct);
                    stats.Opcode.ShouldBe((byte)Opcodes.F_PLAYER_STATS);
                    expectedHex = Convert.ToHexString(stats.Payload);
                }
                await writer.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct);

                var lines = await File.ReadAllLinesAsync(file, ct);
                lines.Length.ShouldBe(2);
                var row = JsonSerializer.Deserialize<JsonElement>(lines[0]);
                row.GetProperty("Sequence").GetInt64().ShouldBe(2);
                row.GetProperty("Hex").GetString().ShouldBe(expectedHex);
                JsonSerializer.Deserialize<JsonElement>(lines[1]).GetProperty("Stop").GetString().ShouldBe("disconnected");
            }
            finally { await writer.StopAsync(CancellationToken.None); }
        }
        finally { dir.Delete(true); }
    }
}
