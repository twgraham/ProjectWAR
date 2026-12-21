using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using Core.Infrastructure.Network;
using Core.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;

namespace WorldServerV2.ProtocolVerification;

/// <summary>File IO and trial coordination stay off the send and simulation threads.</summary>
internal sealed class ProtocolProbeWriter(ProtocolProbeOptions options, ProtocolProbeObserver observer,
    NetworkManager network, ILogger<ProtocolProbeWriter> logger) : BackgroundService
{
    private readonly DisplayTrial _trial = new(options);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        network.ClientConnected += observer.Connected;
        network.ClientDisconnected += observer.Disconnected;
        return base.StartAsync(cancellationToken);
    }

    private GameSession? PlayingSession()
    {
        if (observer.Connection?.Items.TryGetValue(SessionRegistry.ConnectionItemKey, out var value) == true &&
            value is GameSession { State: ClientState.Playing } session)
            return session;
        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var writer = new StreamWriter(options.CaptureFile, fileOptions) { AutoFlush = true };
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (!stoppingToken.IsCancellationRequested)
            {
                while (observer.Writes.TryRead(out var write))
                {
                    var packet = write.Packet;
                    var stage = _trial.Record(packet);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        packet.Connection, packet.Sequence, packet.Opcode, packet.BuiltAt, write.WrittenAt,
                        Hex = Convert.ToHexString(packet.Payload), Stage = stage
                    }));
                }
                if (observer.StopReason != null)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { Stop = observer.StopReason }));
                    break;
                }
                if (options.ArmorTrial || options.FieldTrials)
                    _trial.Advance(options.CaptureFile, PlayingSession());
                await timer.WaitForNextTickAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Protocol probe stopped; gameplay will continue");
        }
        finally
        {
            network.ClientConnected -= observer.Connected;
            network.ClientDisconnected -= observer.Disconnected;
            if (observer.Connection?.PacketFramer is GameServerFramer framer)
                framer.ObservePayload = null;
            observer.Stop("writer-stopped");
            try { _trial.Restore(PlayingSession()); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not restore local display"); }
        }
    }
}

/// <summary>
/// One fixed display trial at a time. File names select a connection, sequence and
/// predefined step; no command contents, packet bytes or field values are read.
/// </summary>
internal sealed class DisplayTrial(ProtocolProbeOptions options)
{
    private sealed record Step(string Name, Opcodes Opcode, byte[] Bytes);
    private ProbePacket? _stats, _health;
    private ushort _oid;
    private Step[] _steps = [];
    private int _index;
    private long _sequence;
    private GameSession? _owner;
    private long _started;
    private bool _waiting;
    private bool HealthTrial => _steps.Length > 0 && _steps[0].Opcode == Opcodes.F_PLAYER_HEALTH;

    internal string? Record(ProbePacket packet)
    {
        var opcode = (Opcodes)packet.Opcode;
        if (opcode == Opcodes.S_PLAYER_INITTED)
        {
            Reset();
            _stats = _health = null;
            _oid = BinaryPrimitives.ReadUInt16BigEndian(packet.Payload);
            return "oid-only";
        }
        if (opcode == Opcodes.F_PLAYER_STATS && (options.ArmorTrial || options.FieldTrials))
            _stats = packet;
        else if (opcode == Opcodes.F_PLAYER_HEALTH && options.FieldTrials)
            _health = packet;
        else if (opcode == Opcodes.F_HIT_PLAYER && _oid != 0 && packet.Payload.Length >= 4 &&
                 BinaryPrimitives.ReadUInt16BigEndian(packet.Payload.AsSpan(2)) == _oid)
        {
            // A real self hit invalidates the previous full health snapshot.
            if (!HealthTrial) { _health = null; return null; }
        }
        else return null;

        if (_owner == null || HealthTrial != (opcode != Opcodes.F_PLAYER_STATS)) return "normal";
        var step = _steps[_index];

        // A newer ordinary update supersedes the trial. Never overwrite it with stale stats.
        if (!_waiting || step.Opcode != opcode || !packet.Payload.AsSpan().SequenceEqual(step.Bytes))
        {
            if (opcode == Opcodes.F_HIT_PLAYER) _health = null;
            Reset();
            return "interrupted";
        }
        _waiting = false;
        _sequence = packet.Sequence;
        if (++_index == _steps.Length) Reset();
        return step.Name;
    }

    internal void Advance(string path, GameSession? session)
    {
        if (_owner != null && (_owner != session || Stopwatch.GetElapsedTime(_started) > TimeSpan.FromSeconds(20)))
        {
            Restore(session);
            return;
        }
        if (_waiting || session == null) return;
        bool Requested(ProbePacket source, long sequence, string name) =>
            File.Exists($"{path}.{source.Connection}.{sequence}.{name}");
        if (_owner == null)
        {
            if (options.FieldTrials && _oid != 0 && _health is { Payload.Length: 16 } health &&
                Requested(health, health.Sequence, "health-setup"))
                _steps = HealthSteps(health.Payload, _oid);
            else if (_stats is { Payload.Length: 72 } stats && stats.Payload[0] == 21)
            {
                foreach (var prefix in new[] { "", "dps-", "battle-", "renown-" })
                {
                    if (prefix == "" ? !options.ArmorTrial : !options.FieldTrials) continue;
                    if (!Requested(stats, stats.Sequence, prefix + "baseline")) continue;
                    _steps = StatsSteps(stats.Payload, prefix);
                    break;
                }
            }
            if (_steps.Length == 0) return;
            _owner = session;
            _started = Stopwatch.GetTimestamp();
        }
        else if (!Requested((HealthTrial ? _health : _stats)!, _sequence, _steps[_index].Name)) return;
        _waiting = true;
        Send(session, _steps[_index]);
    }

    private static Step[] StatsSteps(byte[] original, string prefix)
    {
        var copy = original.ToArray();
        switch (prefix)
        {
            case "": copy[5] ^= 1; break;
            case "dps-": copy[3] ^= 0x40; break; // 64 hundredths
            case "battle-":
            case "renown-":
                var offset = prefix == "battle-" ? 6 : 7;
                if (copy[offset] is < 1 or > 40) return [];
                copy[offset] = (byte)(copy[offset] == 40 ? 39 : copy[offset] + 1);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(prefix));
        }
        return [new(prefix + "baseline", Opcodes.F_PLAYER_STATS, original),
                new(prefix + "change", Opcodes.F_PLAYER_STATS, copy),
                new(prefix + "restore", Opcodes.F_PLAYER_STATS, original)];
    }

    private static Step[] HealthSteps(byte[] original, ushort oid)
    {
        var hp = BinaryPrimitives.ReadUInt32BigEndian(original);
        var max = BinaryPrimitives.ReadUInt32BigEndian(original.AsSpan(4));
        if (hp == 0 || hp > max || max > ushort.MaxValue) return [];
        var setup = original.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(setup, 70_000);
        BinaryPrimitives.WriteUInt32BigEndian(setup.AsSpan(4), 100_000);
        Step Hit(string name, uint value)
        {
            var hit = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(hit, oid);
            BinaryPrimitives.WriteUInt16BigEndian(hit.AsSpan(2), oid);
            BinaryPrimitives.WriteUInt32BigEndian(hit.AsSpan(4), value);
            hit[8] = 65;
            return new(name, Opcodes.F_HIT_PLAYER, hit);
        }
        return [new("health-setup", Opcodes.F_PLAYER_HEALTH, setup),
                Hit("health-limit", 65_535), Hit("health-cross", 65_536),
                new("health-restore", Opcodes.F_PLAYER_HEALTH, original)];
    }

    private static void Send(GameSession session, Step step)
    {
        var bytes = step.Bytes;
        ushort Word(int offset) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset));
        switch (step.Opcode)
        {
            case Opcodes.F_PLAYER_STATS:
                session.SendPlayerStats(new PlayerStatsResponse
                {
                    BaseStatCount = bytes[0], TacticSlots = bytes[1], DpsHundredths = Word(2),
                    Armor = Word(4), BattleLevel = bytes[6], BattleLevelWithRenown = bytes[7],
                    StatEntries = bytes[8..71], Terminator = bytes[71]
                });
                break;
            case Opcodes.F_PLAYER_HEALTH:
                session.SendPlayerHealth(new PlayerHealthResponse
                {
                    Health = BinaryPrimitives.ReadUInt32BigEndian(bytes),
                    MaxHealth = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)),
                    ActionPoints = Word(8), MaxActionPoints = Word(10), Morale = Word(12), MaxMorale = Word(14)
                });
                break;
            case Opcodes.F_HIT_PLAYER:
                session.SendHitPlayer(new HitPlayerResponse
                {
                    CasterOid = Word(0), TargetOid = Word(2),
                    Health = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)), PctHealth = bytes[8]
                });
                break;
        }
    }

    internal void Restore(GameSession? session)
    {
        if (session != null && session == _owner && (_index > 0 || _waiting))
            Send(session, _steps[^1]);
        Reset();
    }

    private void Reset()
    {
        _owner = null;
        _steps = [];
        _index = 0;
        _waiting = false;
    }
}
