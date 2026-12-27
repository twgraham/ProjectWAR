using Core.GameWorld.Spatial;
using Shouldly;

namespace WorldServerV2.Tests.Integration.Gameplay;

public sealed class VisibilityAndTargetingTests
{
    [Fact]
    public async Task Visibility_IncludesTheBoundaryAndExcludesTheNextUnit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        var boundary = player with { X = player.X + RegionConstants.MaxVisibility };

        // Place the distant creature first. The next create must be for the closer one.
        var outside = await scenario.World.SpawnTrainingDummyAsync(boundary with { X = boundary.X + 1 }, ct);
        var inside = await scenario.World.SpawnTrainingDummyAsync(boundary, ct);
        var visible = await scenario.Client.WaitForCreatureAsync(ct);

        visible.Oid.ShouldBe(inside);
        visible.Oid.ShouldNotBe(outside);
        visible.ModelId.ShouldBe((ushort)1234);
        visible.Level.ShouldBe((byte)10);
        visible.X.ShouldBe((uint)boundary.X);
        visible.Y.ShouldBe((uint)boundary.Y);
        visible.State.Oid.ShouldBe(inside);
        visible.State.ZoneId.ShouldBe((byte)boundary.ZoneId);
        visible.State.X.ShouldBe((ushort)(boundary.X - 5 * RegionConstants.CellSize));
        visible.State.Y.ShouldBe((ushort)(boundary.Y - 5 * RegionConstants.CellSize));
        visible.State.PctHealth.ShouldBe((byte)100);
        var snapshot = await scenario.World.ReadPlayerAsync(ct);
        snapshot.VisibleOids.ShouldBe(new[] { inside });
    }

    [Fact]
    public async Task Movement_LeavingAndReturningToVisibilityRemovesAndRecreatesTheSameCreature()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var start = (await scenario.LoginAsync(ct)).Player.Position;
        var boundary = start with { X = start.X + RegionConstants.MaxVisibility };
        var oid = await scenario.World.SpawnTrainingDummyAsync(boundary, ct);
        var first = await scenario.Client.WaitForCreatureAsync(ct);
        first.Oid.ShouldBe(oid);
        (await scenario.Targets.SelectEnemyAsync(first, ct)).TargetOid.ShouldBe(oid);
        await scenario.Targets.ClearAsync(ct);

        // Move far enough to trigger a rescan in each direction.
        var away = start with { X = start.X - RegionConstants.RangeUpdateThreshold };
        await scenario.Movement.SendPositionAsync(away, ct);
        (await scenario.Client.WaitForRemovalAsync(ct)).ShouldBe(oid);
        var outside = await scenario.World.ReadPlayerAsync(ct);
        outside.Position.ShouldBe(away);
        outside.VisibleOids.ShouldNotContain(oid);
        (await scenario.World.ReadHealthAsync(oid, ct)).ShouldBeGreaterThan(0u);

        await scenario.Movement.SendPositionAsync(start, ct);
        var returned = await scenario.Client.WaitForCreatureAsync(ct);
        returned.Oid.ShouldBe(oid);
        returned.X.ShouldBe(first.X);
        returned.Y.ShouldBe(first.Y);
        returned.State.PctHealth.ShouldBe(first.State.PctHealth);
        var inside = await scenario.World.ReadPlayerAsync(ct);
        inside.Position.ShouldBe(start);
        inside.VisibleOids.ShouldBe(new[] { oid });
        (await scenario.Targets.SelectEnemyAsync(returned, ct)).TargetOid.ShouldBe(oid);
        (await scenario.World.ReadPlayerAsync(ct)).TargetOid.ShouldBe(oid);
    }

    [Fact]
    public async Task EnemySelection_SwitchesBetweenVisibleCreaturesAndClearsOnRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scenario = await GameScenario.CreateAsync(ct);
        var entry = await scenario.LoginAsync(ct);
        var player = entry.Player.Position;
        var oid = await scenario.World.SpawnTrainingDummyAsync(player with { X = player.X + 60 }, ct);
        var enemy = await scenario.Client.WaitForCreatureAsync(ct);
        enemy.Oid.ShouldBe(oid);
        enemy.Oid.ShouldNotBe(entry.Identity.Oid);

        var selected = await scenario.Targets.SelectEnemyAsync(enemy, ct);
        selected.PlayerOid.ShouldBe(entry.Identity.Oid);
        selected.TargetOid.ShouldBe(oid);
        (await scenario.World.ReadPlayerAsync(ct)).TargetOid.ShouldBe(oid);

        var otherOid = await scenario.World.SpawnTrainingDummyAsync(player with { Y = player.Y + 60 }, ct);
        var other = await scenario.Client.WaitForCreatureAsync(ct);
        other.Oid.ShouldBe(otherOid);
        other.Oid.ShouldNotBe(oid);
        var switched = await scenario.Targets.SelectEnemyAsync(other, ct);
        switched.PlayerOid.ShouldBe(entry.Identity.Oid);
        switched.TargetOid.ShouldBe(otherOid);
        (await scenario.World.ReadPlayerAsync(ct)).TargetOid.ShouldBe(otherOid);

        var cleared = await scenario.Targets.ClearAsync(ct);
        cleared.PlayerOid.ShouldBe(entry.Identity.Oid);
        cleared.TargetOid.ShouldBe((ushort)0);
        var snapshot = await scenario.World.ReadPlayerAsync(ct);
        snapshot.TargetOid.ShouldBe((ushort)0);
        snapshot.VisibleOids.ShouldContain(oid);
        snapshot.VisibleOids.ShouldContain(otherOid);
    }
}
