using Core.Domain.Entities;
using Core.GameWorld.Entities;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.Tests.Integration.Gameplay;

internal sealed class ScenarioMovement(ScenarioClient client, ushort playerOid, ZoneInfo zone)
{
    public Task SendPositionAsync(WorldPosition position, CancellationToken ct)
    {
        if (position.RegionId != zone.Region || position.ZoneId != zone.ZoneId)
            throw new ArgumentException("Position must be in the login zone.", nameof(position));

        var (x, y) = position.ToZoneLocal(zone.OffX, zone.OffY);
        var data = PlayerStatePayloads.BuildStandardPosition(
            pid: playerOid, speed: 0, movementMode: 0, direction: 0, movementFlags: 0,
            heading: position.Heading * MathF.Tau / 4095,
            x: checked((ushort)x), y: checked((ushort)y), zoneId: position.ZoneId, z: checked((ushort)position.Z));
        return client.SendAsync(Opcodes.F_PLAYER_STATE2, new PlayerStateRequest { Data = data }, ct);
    }
}
