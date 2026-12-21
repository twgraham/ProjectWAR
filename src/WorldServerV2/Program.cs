using System.Net;
using Core.GameWorld;
using Core.Infrastructure.Network;
using Core.Infrastructure.Network.Serialization;
using Grpc.Net.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;
using Npgsql;
using WorldServerV2.Config;
using WorldServerV2.Extensions;
using WorldServerV2.Network;
using WorldServerV2.ProtocolVerification;
using WorldServerV2.Services;
using WorldServerV2.Telemetry;

try
{
    var builder = Host.CreateDefaultBuilder()
        .ConfigureAppConfiguration((ctx, config) =>
        {
            config
                .AddJsonFile("appsettings.json", optional: true)
                .AddJsonFile($"appsettings.{ctx.HostingEnvironment.EnvironmentName}.json", optional: true)
                .AddUserSecrets<Program>();
        })
        .ConfigureServices((ctx, s) =>
        {
            s.AddLogging(builder =>
            {
                builder.ClearProviders()
                    .SetMinimumLevel(LogLevel.Trace)
                    .AddNLog();
            });
            
            var accountCacherConfig = ctx.Configuration.GetSection("accountService").Get<AccountCacherConfig>()
                ?? throw new ConfigurationException("Missing or invalid accountService configuration section.");

            var accountMgrClient = new AccountMgr.AccountMgrClient(
                GrpcChannel.ForAddress(accountCacherConfig.BaseUrl, new GrpcChannelOptions
                {
                    HttpHandler = new HttpClientHandler
                    {
                        ServerCertificateCustomValidationCallback = (_, _, _, _) => true
                    }
                }));
            
            // gRPC client for account management service
            s.AddSingleton(accountMgrClient);
            
            var realmConfig = accountMgrClient.GetRealm(new GetRealmRequest { RealmId = ctx.Configuration.GetValue<uint>("realmId") });

            // Realm identity
            s.AddSingleton(realmConfig.Realm);
            s.AddSingleton<IPacketSerializerContext, GameServerContext>();
            s.AddSingleton<ICharacterService, CharacterService>();
            s.AddGameSessions();
            
            var databaseConfig = ctx.Configuration.GetSection("database").Get<DatabaseConfig>()
                ?? throw new ConfigurationException("Missing or invalid database configuration section.");

            var postgresConfig = new NpgsqlConnectionStringBuilder
            {
                Host = databaseConfig.Host,
                Port = databaseConfig.Port,
                Database = databaseConfig.Database,
                Username = databaseConfig.Username,
                Password = databaseConfig.Password,
            };
            
            s.AddGameData(postgresConfig.ToString());
            
            var characterDatabaseConfig = ctx.Configuration.GetSection("characterDatabase").Get<DatabaseConfig>()
                ?? databaseConfig; // Fall back to the same DB if no separate config is provided
            
            var characterPostgresConfig = new NpgsqlConnectionStringBuilder
            {
                Host = characterDatabaseConfig.Host,
                Port = characterDatabaseConfig.Port,
                Database = characterDatabaseConfig.Database,
                Username = characterDatabaseConfig.Username,
                Password = characterDatabaseConfig.Password,
            };
            
            s.AddCharacterData(characterPostgresConfig.ToString());

            s.AddWorldServerTelemetry(ctx.Configuration);

            if (ctx.HostingEnvironment.IsDevelopment() &&
                ctx.Configuration["ProtocolProbe:CaptureFile"] is { Length: > 0 } captureFile)
            {
                if (!Path.IsPathFullyQualified(captureFile))
                    Console.Error.WriteLine("ProtocolProbe requires an absolute, new capture file.");
                else
                {
                    s.AddSingleton(new ProtocolProbeOptions(captureFile,
                        ctx.Configuration.GetValue<bool>("ProtocolProbe:ArmorTrial"),
                        ctx.Configuration.GetValue<bool>("ProtocolProbe:FieldTrials")));
                    s.AddSingleton<ProtocolProbeObserver>();
                    s.AddHostedService<ProtocolProbeWriter>();
                }
            }

            s.AddWorldTopology()
                .RegisterHandlers();
            
            s.AddOcclusion(ctx.Configuration["occlusion"]!);

            s.AddServerNetworking(IPEndPoint.Parse($"0.0.0.0:{realmConfig.Realm.Port}"))
                .WithPacketFramer<GameServerFramer>(ServiceLifetime.Scoped)
                .WithPacketSerializer<BinaryPacketSerializer>(ServiceLifetime.Scoped)
                .AddDefaultPacketHandlers();

            s.AddSingleton<PlayerService>();
            s.AddSingleton<WorldService>();
            s.AddSingleton<CombatService>();
            s.AddHostedService<WorldHostedService>();
        });

    var host = builder.Build();
    
    await host.RunAsync();
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[FATAL] {ex.Message}");
}
