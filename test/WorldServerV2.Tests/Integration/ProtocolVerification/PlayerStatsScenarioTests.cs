using Shouldly;
using WorldServerV2.Network.Dtos;
using WorldServerV2.ProtocolVerification;

namespace WorldServerV2.Tests.Integration.ProtocolVerification;

public sealed class PlayerStatsScenarioTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Stats_SerializeDistinctFieldsAndPreserveSuccessiveUpdates()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await SimulatedScenario.StartAsync(ct);
        var stats = new PlayerStatsResponse
        {
            TacticSlots = 3, DpsHundredths = 1234,
            Armor = 0x1234, BattleLevel = 31, BattleLevelWithRenown = 34
        };
        for (byte i = 1; i <= 21; i++)
            stats.SetStat(i - 1, i, (ushort)(0x100 + i));

        var first = await scenario.Player.SendStatsAsync(stats, ct);
        output.WriteLine(first.ToString());
        stats.Armor = 0x4321;
        var second = await scenario.Player.SendStatsAsync(stats, ct);
        output.WriteLine(second.ToString());

        // Independent fixture: eight-byte header, 21 ID/u16 entries, legacy trailing zero.
        const string entries = "0101010201020301030401040501050601060701070801080901090A010A" +
                               "0B010B0C010C0D010D0E010E0F010F10011011011112011213011314011415011500";
        first.Payload.ShouldBe(Convert.FromHexString("150304D212341F22" + entries));
        second.Payload.ShouldBe(Convert.FromHexString("150304D243211F22" + entries));
        second.ConnectionId.ShouldBe(first.ConnectionId);
        second.Sequence.ShouldBe(first.Sequence + 1);
    }

    [Fact]
    public void Recorder_MatchesBufferIdentityInWriteOrder()
    {
        var recorder = new ProtocolProbeObserver(new("", false));
        byte[] first = [1, 2], second = [3, 2];
        recorder.Capture(first, 0x46, first);
        recorder.Capture(second, 0x46, second);
        first[0] = 3;
        recorder.Written(second, true);
        recorder.Written(first, true);
        recorder.Writes.TryRead(out var earlier).ShouldBeTrue();
        earlier!.Packet.Sequence.ShouldBe(1);
        earlier.Packet.Payload.ShouldBe(new byte[] { 3, 2 });
        recorder.Writes.TryRead(out var write).ShouldBeTrue();
        write!.Packet.Sequence.ShouldBe(2);
        write.Packet.Payload.ShouldBe(new byte[] { 1, 2 });
        recorder.Writes.TryRead(out _).ShouldBeFalse();
    }
}
