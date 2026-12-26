using System.Text.Json;
using Core.Infrastructure.Network;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace WorldServerV2.ProtocolVerification;

/// <summary>Persist confirmed writes off the transport threads.</summary>
internal sealed class ProtocolProbeWriter(ProtocolProbeOptions options, ProtocolProbeObserver observer,
    NetworkManager network, ILogger<ProtocolProbeWriter> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        network.ClientConnected += observer.Connected;
        network.ClientDisconnected += observer.Disconnected;
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var writer = new StreamWriter(options.CaptureFile, fileOptions) { AutoFlush = true };
            // Complete the channel on shutdown so confirmed writes drain before the stop record.
            using var registration = stoppingToken.Register(() => observer.Stop("writer-stopped"));
            await foreach (var write in observer.Writes.ReadAllAsync())
            {
                var packet = write.Packet;
                await writer.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    packet.Connection, packet.Sequence, packet.Opcode, packet.BuiltAt, write.WrittenAt,
                    Hex = Convert.ToHexString(packet.Payload)
                }));
            }
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { Stop = observer.StopReason }));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Protocol probe stopped; gameplay will continue");
        }
        finally
        {
            network.ClientConnected -= observer.Connected;
            network.ClientDisconnected -= observer.Disconnected;
            observer.Stop("writer-stopped");
        }
    }
}
