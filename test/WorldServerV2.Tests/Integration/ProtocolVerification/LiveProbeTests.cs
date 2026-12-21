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
        var probe = new ProtocolProbeObserver(new("", false));
        probe.Capture(0x8A, [1]).ShouldBeNull();
        probe.Capture(0x88, [0, 1, 2]).ShouldBeNull();
        probe.Capture(0xE4, [0, 1, 27, 1]).ShouldBeNull();
        probe.Writes.TryRead(out _).ShouldBeFalse();
        byte[] data = [0, 1, 26, 1];
        var completed = probe.Capture(0xE4, data);
        data[3] = 0;
        probe.Writes.TryRead(out _).ShouldBeFalse();
        completed!(4, true);
        probe.Writes.TryRead(out var write).ShouldBeTrue();
        write!.Packet.Payload[3].ShouldBe((byte)1);
        probe.Capture(0x46, [2])!.Invoke(5, false);
        probe.Writes.TryRead(out _).ShouldBeFalse();
        probe.StopReason.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("", 5, 0x35, false)]
    [InlineData("", 5, 0x35, true)]
    [InlineData("dps-", 3, 0xB4, false)]
    [InlineData("battle-", 6, 14, false)]
    [InlineData("renown-", 7, 13, false)]
    public async Task StatsTrial_UsesLatestSuccessfulStatsAndRestoresExactBytes(
        string prefix, int offset, byte changed, bool stopDuringChange)
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "capture.jsonl");
            var options = new ProtocolProbeOptions(file, prefix == "", prefix != "");
            var observer = new ProtocolProbeObserver(options);
            await using var harness = await GameServerTestHarness.StartAsync();
            using var writer = new ProtocolProbeWriter(options, observer,
                harness.Services.GetRequiredService<NetworkManager>(), NullLogger<ProtocolProbeWriter>.Instance);
            await writer.StartAsync(ct);
            try
            {
                await using var client = await harness.ConnectClientAsync(ct);
                (await harness.WaitForSessionCountAsync(1)).ShouldBe(1);
                var session = harness.SessionRegistry.ActiveSessions.Single();
                session.MoveToPlaying();
                var stats = new PlayerStatsResponse { Armor = 0x1234, BattleLevelWithRenown = 12, BattleLevel = 13 };
                stats.SetStat(0, 1, 333);
                session.SendPlayerStats(stats);
                var original = (await client.ReadResponseAsync(ct)).Payload;
                var expected = original.ToArray();
                var count = 0;
                async Task<JsonElement> ReadNext(string stage)
                {
                    count++;
                    for (var i = 0; i < 100; i++)
                    {
                        if (File.Exists(file))
                        {
                            var text = await File.ReadAllTextAsync(file, ct);
                            var lines = text.Split('\n');
                            if (lines.Length > count)
                            {
                                var row = JsonSerializer.Deserialize<JsonElement>(lines[count - 1]);
                                row.GetProperty("Stage").GetString().ShouldBe(stage);
                                row.GetProperty("Hex").GetString().ShouldBe(Convert.ToHexString(expected));
                                return row;
                            }
                        }
                        await Task.Delay(30, ct);
                    }
                    throw new TimeoutException(stage);
                }
                var previous = await ReadNext("normal");
                foreach (var stage in new[] { "baseline", "change", "restore" })
                {
                    if (stopDuringChange && stage == "restore")
                    {
                        await writer.StopAsync(ct);
                        var restored = await client.ReadResponseAsync(ct);
                        restored.Payload.ShouldBe(original);
                        return;
                    }
                    var marker = $"{file}.{previous.GetProperty("Connection")}.{previous.GetProperty("Sequence")}.{prefix}{stage}";
                    File.Create(marker).Dispose();
                    expected[offset] = stage == "change" ? changed : original[offset];
                    var packet = await client.ReadResponseAsync(ct);
                    packet.Opcode.ShouldBe((byte)0x46);
                    packet.Payload.ShouldBe(expected);
                    previous = await ReadNext(prefix + stage);
                }
                expected.ShouldBe(original);
            }
            finally { await writer.StopAsync(CancellationToken.None); }
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthTrial_UsesOwnOidAndRestoresResourcesAcrossBoundary(bool interrupt)
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "probe.jsonl");
            var options = new ProtocolProbeOptions(file, false, true);
            var observer = new ProtocolProbeObserver(options);
            await using var harness = await GameServerTestHarness.StartAsync();
            using var writer = new ProtocolProbeWriter(options, observer,
                harness.Services.GetRequiredService<NetworkManager>(), NullLogger<ProtocolProbeWriter>.Instance);
            await writer.StartAsync(ct);
            try
            {
                await using var client = await harness.ConnectClientAsync(ct);
                (await harness.WaitForSessionCountAsync(1)).ShouldBe(1);
                var session = harness.SessionRegistry.ActiveSessions.Single();
                session.MoveToPlaying();
                session.SendPlayerInitted(new PlayerInittedResponse { Oid = 0x1234, CharacterId = 0xDEADBEEF });
                session.SendPlayerHealth(new PlayerHealthResponse
                {
                    Health = 450, MaxHealth = 500, ActionPoints = 180, MaxActionPoints = 250, Morale = 45
                });
                (await client.ReadResponseAsync(ct)).Opcode.ShouldBe((byte)0x88);
                var original = (await client.ReadResponseAsync(ct)).Payload;
                async Task<JsonElement> Row(int number)
                {
                    for (int i = 0; i < 100; i++)
                    {
                        if (File.Exists(file))
                        {
                            var lines = (await File.ReadAllTextAsync(file, ct)).Split('\n');
                            if (lines.Length > number) return JsonSerializer.Deserialize<JsonElement>(lines[number - 1]);
                        }
                        await Task.Delay(30, ct);
                    }
                    throw new TimeoutException();
                }
                (await Row(1)).GetProperty("Hex").GetString().ShouldBe("1234");
                var previous = await Row(2);
                var n = 2;
                foreach (var (stage, opcode, hex) in new[]
                {
                    ("health-setup", 5, "00011170000186A000B400FA002D0E10"),
                    ("health-limit", 20, "123412340000FFFF41000000"),
                    ("health-cross", 20, "123412340001000041000000"),
                    ("health-restore", 5, Convert.ToHexString(original))
                })
                {
                    if (interrupt && stage == "health-cross")
                    {
                        await writer.StopAsync(ct);
                        (await client.ReadResponseAsync(ct)).Payload.ShouldBe(original);
                        return;
                    }
                    File.Create($"{file}.{previous.GetProperty("Connection")}.{previous.GetProperty("Sequence")}.{stage}").Dispose();
                    var response = await client.ReadResponseAsync(ct);
                    response.Opcode.ShouldBe((byte)opcode);
                    response.Payload.ShouldBe(Convert.FromHexString(hex));
                    previous = await Row(++n);
                    previous.GetProperty("Stage").GetString().ShouldBe(stage);
                }
            }
            finally { await writer.StopAsync(CancellationToken.None); }
        }
        finally { dir.Delete(true); }
    }
}
