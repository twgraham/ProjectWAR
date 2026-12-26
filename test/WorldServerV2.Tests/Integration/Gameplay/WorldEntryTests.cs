using Core.GameWorld.Entities;
using Core.Session;
using Shouldly;

namespace WorldServerV2.Tests.Integration.Gameplay;

public sealed class WorldEntryTests
{
    [Fact]
    public async Task Login_ActivatesTheCharacterAnnouncedToTheClient()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);

        entry.AccountId.ShouldBe(FixtureAccount.Id);
        entry.State.ShouldBe(ClientState.Playing);
        entry.Identity.CharacterId.ShouldBe(100u);
        entry.Identity.Oid.ShouldNotBe((ushort)0);
        entry.CompletedOid.ShouldBe(entry.Identity.Oid);
        entry.Player.CharacterId.ShouldBe(entry.Identity.CharacterId);
        entry.Player.IsActive.ShouldBeTrue();
        entry.Player.Position.ShouldBe(new WorldPosition(1, 22000, 22000, 1000, 2048, 100));
        entry.Identity.WorldX.ShouldBe((uint)entry.Player.Position.X);
        entry.Identity.WorldY.ShouldBe((uint)entry.Player.Position.Y);
        entry.Identity.WorldZ.ShouldBe((ushort)entry.Player.Position.Z);
        entry.Stats.Count.ShouldBe(2);
        entry.Stats[0].Length.ShouldBe(72);
        entry.Stats[0][6..8].ShouldBe(new byte[] { 10, 10 });
        entry.Stats[0][8..11].ShouldBe(new byte[] { 1, 0, 50 }); // Strength
        entry.Stats[0][20..23].ShouldBe(new byte[] { 5, 0, 100 }); // Wounds
        entry.Stats[1].ShouldBe(entry.Stats[0]);
    }
}
