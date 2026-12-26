using System.Buffers;
using System.Net;
using Core.GameWorld;
using Core.GameWorld.DataStore;
using Core.GameWorld.Entities;
using Core.GameWorld.Spatial;
using Core.GameWorld.Telemetry;
using Core.Infrastructure.Network;
using Core.Infrastructure.Network.Serialization;
using Core.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WorldServerV2.Extensions;
using WorldServerV2.Network;
using WorldServerV2.Network.Dtos;
using WorldServerV2.Services;
using WorldServerV2.Telemetry;

namespace WorldServerV2.Tests.Integration.Gameplay;

/// <summary>One loopback peer and an isolated, ticking world per test.</summary>
internal sealed class GameScenario : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly GameClientSimulator _client = new();
    private readonly BinaryPacketSerializer _codec = new(new GameServerContext());
    private readonly TaskCompletionSource<GameSession> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _worldEnter = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private GameScenario()
    {
        _host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddLogging(log => log.AddConsole().SetMinimumLevel(LogLevel.Warning));
            var account = new FixtureAccount();
            services.AddSingleton<AccountMgr.AccountMgrClient>(account);
            services.AddSingleton<ICharacterService>(account);
            services.AddSingleton(new RealmInfo { RealmId = 1, Name = "TestRealm" });
            services.AddSingleton<IGameDataStore>(FixtureAccount.CreateWorld());
            services.AddSingleton<IWorldServerMetrics, WorldServerMetrics>();
            services.AddSingleton<IPacketSerializerContext, GameServerContext>();
            services.AddGameSessions();
            services.AddWorldTopology().RegisterHandlers();
            services.AddSingleton<PlayerService>();
            services.AddSingleton<WorldService>();
            services.AddSingleton<CombatService>();
            services.AddHostedService<WorldHostedService>();
            services.AddServerNetworking(new IPEndPoint(IPAddress.Loopback, 0))
                .WithPacketFramer<GameServerFramer>(ServiceLifetime.Scoped)
                .WithPacketSerializer<BinaryPacketSerializer>(ServiceLifetime.Scoped)
                .AddDefaultPacketHandlers();
        }).Build();
    }

    public static async Task<GameScenario> CreateAsync(CancellationToken ct)
    {
        var scenario = new GameScenario();
        try
        {
            await scenario._host.StartAsync(ct);
            var network = scenario._host.Services.GetRequiredService<NetworkManager>();
            // SessionLifecycleService subscribed during startup, before this callback.
            network.ClientConnected += connection =>
            {
                var session = connection.Session;
                session.OnClientStateChanged += (_, state) =>
                {
                    if (state == ClientState.WorldEnter) scenario._worldEnter.TrySetResult();
                };
                scenario._connected.TrySetResult(session);
            };
            await scenario._client.ConnectAsync(network.LocalEndpoint, ct);
            await scenario._connected.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return scenario;
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
    }

    public async Task<WorldEntry> LoginAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var session = await _connected.Task;
        await SelectCharacterAsync(ct);
        var (identity, completedOid, stats) = await InitializeAsync(ct);
        var player = await ActivateAsync(identity, ct);
        return new WorldEntry(session.State, session.AccountId, identity, completedOid, stats, player);
    }

    private async Task SelectCharacterAsync(CancellationToken ct)
    {
        await SendAsync(Opcodes.F_ENCRYPTKEY, new EncryptKeyRequest(), ct);
        await ExpectAsync(Opcodes.F_RECEIVE_ENCRYPTKEY, ct);
        await SendAsync(Opcodes.F_CONNECT, new ConnectRequest
        {
            Username = FixtureAccount.Username, Token = FixtureAccount.Token, ProtocolVersion = 1
        }, ct);
        var connected = _codec.Deserialize<ConnectResponse>(await ExpectAsync(Opcodes.S_CONNECTED, ct));
        await SendAsync(Opcodes.F_REQUEST_CHAR, new RequestCharacterRequest(), ct);
        var roster = _codec.Deserialize<RequestCharacterResponse>(await ExpectAsync(Opcodes.F_REQUEST_CHAR_RESPONSE, ct));
        var slot = Array.FindIndex(roster.Characters, character => character.Name == FixtureAccount.Name);
        if (slot < 0) throw new InvalidDataException("Fixture character missing from the character list.");
        await SendAsync(Opcodes.F_PLAYER_ENTER_FULL, new PlayerEnterRequest
        {
            ServerID = connected.RealmId, CharacterName = roster.Characters[slot].Name,
            CharacterSlot = (byte)slot, Language = string.Empty
        }, ct);
        await ExpectAsync(Opcodes.S_PID_ASSIGN, ct);
        await SendAsync(Opcodes.F_DUMP_ARENAS_LARGE, new DumpArenasLargeRequest { CharacterSlot = (byte)slot }, ct);
        await ExpectAsync(Opcodes.F_WORLD_ENTER, ct);
        await SendAsync(Opcodes.F_OPEN_GAME, new OpenGameRequest(), ct);
        await ExpectAsync(Opcodes.S_GAME_OPENED, ct);
    }

    private async Task<(PlayerInittedResponse, ushort, List<byte[]>)> InitializeAsync(CancellationToken ct)
    {
        await SendAsync(Opcodes.F_INIT_PLAYER, new InitializePlayerRequest { Unk9 = new byte[5] }, ct);
        await ExpectAsync(Opcodes.F_MAX_VELOCITY, ct);
        var identity = _codec.Deserialize<PlayerInittedResponse>(await ExpectAsync(Opcodes.S_PLAYER_INITTED, ct));
        var stats = new List<byte[]>();
        while (true)
        {
            var (opcode, payload) = await _client.ReadResponseAsync(ct);
            if (opcode == (byte)Opcodes.F_PLAYER_STATS) stats.Add(payload);
            if (opcode != (byte)Opcodes.F_PLAYER_INIT_COMPLETE) continue;
            var complete = _codec.Deserialize<PlayerInitCompleteResponse>(payload);
            // The handler queues INIT_COMPLETE just before it changes the session state.
            await _worldEnter.Task.WaitAsync(ct);
            return (identity, complete.Oid, stats);
        }
    }

    private async Task<PlayerSnapshot> ActivateAsync(PlayerInittedResponse identity, CancellationToken ct)
    {
        await SendAsync(Opcodes.F_REQUEST_WORLD_LARGE, new RequestWorldLargeRequest { Data = [] }, ct);
        await ExpectAsync(Opcodes.F_SET_TIME, ct);
        await ExpectAsync(Opcodes.S_WORLD_SENT, ct);
        await SendAsync(Opcodes.F_DUMP_STATICS, new DumpStaticsRequest(), ct);

        // DUMP_STATICS has no response. A subsequent pong establishes handler order;
        // the region action then observes the activation on its owning tick thread.
        await SendAsync(Opcodes.F_PING, new PingRequest(), ct);
        await ExpectAsync(Opcodes.S_PONG, ct);
        var region = _host.Services.GetRequiredService<RegionManager>().Get(identity.RegionId)
            ?? throw new InvalidOperationException("No region for the initialized player.");
        var read = new ReadPlayer(identity.Oid);
        region.EnqueueAction(read);
        return await read.Result.Task.WaitAsync(ct);
    }

    private Task SendAsync<T>(Opcodes opcode, T request, CancellationToken ct)
    {
        var buffer = new ArrayBufferWriter<byte>();
        _codec.Serialize(buffer, request);
        return _client.SendPacketAsync((byte)opcode, buffer.WrittenMemory, ct: ct);
    }

    private async Task<byte[]> ExpectAsync(Opcodes expected, CancellationToken ct)
    {
        try
        {
            var (opcode, payload) = await _client.ReadResponseAsync(ct);
            if ((Opcodes)opcode != expected)
                throw new InvalidDataException($"Expected {expected}, received {(Opcodes)opcode}.");
            return payload;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {expected}.", ex);
        }
    }

    private sealed class ReadPlayer(ushort oid) : IRegionAction
    {
        public TaskCompletionSource<PlayerSnapshot> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Execute(IRegionActionContext context, long tick)
        {
            if (context.GetEntity(oid) is PlayerEntity player)
                Result.SetResult(new(player.CharacterId, player.Position, player.IsActive));
            else
                Result.SetException(new InvalidOperationException($"No player at OID {oid}."));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        try { await _host.StopAsync(TimeSpan.FromSeconds(5)); }
        finally { _host.Dispose(); }
    }
}

internal sealed record PlayerSnapshot(uint CharacterId, WorldPosition Position, bool IsActive);
internal sealed record WorldEntry(ClientState State, uint? AccountId, PlayerInittedResponse Identity,
    ushort CompletedOid, IReadOnlyList<byte[]> Stats, PlayerSnapshot Player);
