using System.Collections.Frozen;
using Core.Domain.Entities;
using Core.GameWorld.DataStore;
using Core.GameWorld.DataStore.Models;
using Core.GameWorld.Stats;
using Grpc.Core;
using WorldServerV2.Data.Models;
using WorldServerV2.Services;

namespace WorldServerV2.Tests.Integration.Gameplay;

/// <summary>One synthetic account and character per host. No external RPCs or persistence.</summary>
internal sealed class FixtureAccount : AccountMgr.AccountMgrClient, ICharacterService
{
    public const uint Id = 42;
    public const string Username = "fixture";
    public const string Token = "local-test-token";
    public const string Name = "Ironbreaker";

    private readonly Character _character = new()
    {
        AccountId = (int)Id, CharacterId = 100, SlotId = 0, Name = Name, Surname = "",
        Career = 20, CareerLine = 1, Realm = 1, Level = 10, Traits = new byte[8], Items = [],
        Value = new CharacterValue
        {
            Level = 10, Speed = 100, RegionId = 1, ZoneId = 100,
            WorldX = 22000, WorldY = 22000, WorldZ = 1000, WorldO = 2048
        }
    };

    public static GameDataStore CreateWorld()
    {
        var stats = new Dictionary<(byte, byte), CareerStatEntry[]>
        {
            [(1, 10)] = [new(StatId.Strength, 50), new(StatId.Wounds, 100)]
        };
        return TestGameData.Create(new CareerStatData(stats.ToFrozenDictionary()), AbilityData.Empty,
            new ZoneInfo { ZoneId = 100, Region = 1, OffX = 5, OffY = 5, Name = "TestZone" });
    }

    public override AsyncUnaryCall<CheckTokenResponse> CheckTokenAsync(CheckTokenRequest request, CallOptions options)
        => Reply(new CheckTokenResponse
        {
            Result = request.Username == Username && request.Token == Token
                ? AuthResult.AuthSuccess : AuthResult.AuthInvalidCredentials
        });

    public override AsyncUnaryCall<GetAccountResponse> GetAccountAsync(GetAccountRequest request, CallOptions options)
        => Reply(new GetAccountResponse { Account = new AccountInfo { Id = Id, Username = Username } });

    public override IsIpBannedResponse IsIpBanned(IsIpBannedRequest request, CallOptions options) => new();

    private static AsyncUnaryCall<T> Reply<T>(T value) =>
        new(Task.FromResult(value), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });

    public Task<IReadOnlyList<Character>> GetCharactersForAccountAsync(uint accountId)
        => Task.FromResult<IReadOnlyList<Character>>(accountId == Id ? [_character] : []);

    public Task LoadDirectoryAsync() => Task.CompletedTask;
    public CharacterSummary? FindByName(string name) => throw new NotSupportedException();
    public CharacterSummary? FindById(uint characterId) => throw new NotSupportedException();
    public Task CreateCharacterAsync(uint accountId, ushort realmId, NewCharacter request) => throw new NotSupportedException();
    public Task DeleteCharacterAsync(Character character) => throw new NotSupportedException();
}
