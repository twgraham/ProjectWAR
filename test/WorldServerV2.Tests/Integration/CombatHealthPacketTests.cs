using Core.Domain.Entities;
using Core.GameWorld.Combat;
using Core.GameWorld.Entities;
using Core.GameWorld.Events;
using Core.Session;
using Shouldly;
using WorldServerV2.Network;
using WorldServerV2.RegionHandlers;

namespace WorldServerV2.Tests.Integration;

public sealed class CombatHealthPacketTests
{
    [Theory]
    [InlineData(false, 65535, "123456780000FFFF41000000")]
    [InlineData(false, 65536, "123456780001000041000000")]
    [InlineData(true, 65535, "123456780000FFFF41000000")]
    [InlineData(true, 65536, "123456780001000041000000")]
    public async Task PostDamageHit_CarriesFullHealthBeforePlayerHealth(bool autoAttack, int hp, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await GameServerTestHarness.StartAsync();
        await using var client = await server.ConnectClientAsync(ct);
        (await server.WaitForSessionCountAsync(1)).ShouldBe(1);
        var caster = new PlayerEntity(0x1234, new Character { CharacterId = 1, Name = "Caster" }, 1000);
        var target = new PlayerEntity(0x5678, new Character { CharacterId = 2, Name = "Target" }, 100000);
        var damage = target.Health.TakeDamage(100000 - (uint)hp);
        var handler = new CombatRegionHandler(new Resolver(target, server.SessionRegistry.ActiveSessions.Single()));

        if (autoAttack)
            handler.Handle(new AutoAttackDamageDealt(caster, target, new DamageContext { FinalDamage = damage }));
        else
            handler.Handle(new DamageDealt(caster, target, 1, 0, damage, 0, 0, false, false, default));

        (await client.ReadResponseAsync(ct)).Opcode.ShouldBe((byte)Opcodes.F_CAST_PLAYER_EFFECT);
        var hit = await client.ReadResponseAsync(ct);
        hit.Opcode.ShouldBe((byte)Opcodes.F_HIT_PLAYER);
        hit.Payload.ShouldBe(Convert.FromHexString(expected));
        var health = await client.ReadResponseAsync(ct);
        health.Opcode.ShouldBe((byte)Opcodes.F_PLAYER_HEALTH);
        health.Payload[..4].ShouldBe(hit.Payload[4..8]);
    }

    private sealed class Resolver(PlayerEntity target, GameSession session) : ISessionResolver<PlayerEntity>
    {
        public GameSession? GetSession(PlayerEntity player) => player == target ? session : null;
    }
}
