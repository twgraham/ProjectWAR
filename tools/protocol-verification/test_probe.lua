-- Offline smoke test. These stand-ins exercise our code, not WAR's log writer.
local messages = {}
local registered = {}
SystemData = { Events = { PLAYER_STATS_UPDATED = 42, PLAYER_CUR_HIT_POINTS_UPDATED = 43,
    PLAYER_CUR_ACTION_POINTS_UPDATED = 44, PLAYER_MORALE_UPDATED = 45,
    PLAYER_COMBAT_FLAG_UPDATED = 46, PLAYER_TARGET_UPDATED = 47 } }
GameData = { Player = {} }
towstring = function(value) return value end
TextLogCreate = function(name, size) assert(name == "WarTestProbe" and size > 0) end
TextLogAddFilterType = function() end
TextLogSetEnabled = function() end
TextLogSetFilterEnabled = function() end
TextLogSetIncrementalSaving = function(name, enabled, path)
    assert(path == "logs/WarTestProbe.log")
end
TextLogAddEntry = function(name, filter, message)
    assert(name == "WarTestProbe" and filter == 1)
    table.insert(messages, message)
end
RegisterEventHandler = function(event, handler)
    assert(not registered[event])
    registered[event] = handler
end
UnregisterEventHandler = function(event, handler)
    assert(handler == registered[event])
    registered[event] = nil
end
TextLogDestroy = function() end

dofile("WarTestProbe/WarTestProbe.lua")
WarTestProbe.Initialize()
assert(registered[42] == "WarTestProbe.OnStats" and messages[1] == "WTP1|ready|END")
WarTestProbe.OnStats()
assert(messages[2] == "WTP1|stats|1|?|?|?|?|END")
GameData.Player = { dpsValue = 12.339999, armorValue = 4660, battleLevel = 31, battleLevelWithRenown = 34 }
WarTestProbe.OnStats()
assert(messages[3] == "WTP1|stats|2|1234|4660|31|34|END")
GameData.Player.hitPoints = { current = 70000, maximum = 80000 }
GameData.Player.actionPoints = { current = 150, maximum = 250 }
GameData.Player.inCombat = false
WarTestProbe.OnHealth()
WarTestProbe.OnAction()
WarTestProbe.OnMorale(25, 1)
WarTestProbe.OnCombat()
WarTestProbe.OnTarget("hostile", 123, 2)
assert(messages[4] == "WTP1|hp|1|70000|80000|?|END")
assert(messages[5] == "WTP1|ap|2|150|250|?|END")
assert(messages[6] == "WTP1|morale|3|25|1|?|END")
assert(messages[7] == "WTP1|combat|4|0|?|?|END")
assert(messages[8] == "WTP1|target|5|?|123|2|END")
WarTestProbe.Shutdown()
assert(not next(registered))
print("WarTestProbe mock lifecycle passed")
