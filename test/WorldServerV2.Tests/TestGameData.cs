using System.Collections.Frozen;
using System.Collections.Immutable;
using Core.Domain.Entities;
using Core.Domain.ValueObjects;
using Core.GameWorld.DataStore;
using Core.GameWorld.DataStore.Models;
using Core.GameWorld.Items;
using WorldServerV2.Data;
using ItemData = Core.GameWorld.DataStore.Models.ItemData;

namespace WorldServerV2.Tests;

internal static class TestGameData
{
    internal static GameDataStore Create(CareerStatData data, AbilityData abilityData,
        ZoneInfo[]? zones = null, CreatureProto[]? creatures = null, SpawnData? spawns = null)
    {
        var store = new GameDataStore();
        store.Initialize(new GameDataStore.Snapshot(
            new ClassData(
                FrozenDictionary<Class, ClassInfo>.Empty,
                FrozenDictionary<Class, List<ClassInfoItem>>.Empty),
            new ItemData(
                FrozenDictionary<uint, ItemDefinition>.Empty,
                FrozenDictionary<uint, ItemSetDefinition>.Empty),
            new CreatureData(
                (creatures ?? []).ToFrozenDictionary(creature => creature.Entry),
                FrozenDictionary<uint, CreatureSpawn>.Empty,
                FrozenDictionary<uint, ImmutableArray<CreatureItem>>.Empty,
                FrozenDictionary<uint, ImmutableArray<CreatureStatEntry>>.Empty),
            new ZoneData(
                (zones ?? []).ToFrozenDictionary(zone => zone.ZoneId),
                FrozenDictionary<uint, ZoneJump>.Empty),
            data,
            abilityData,
            spawns ?? SpawnData.Empty));
        return store;
    }
}
