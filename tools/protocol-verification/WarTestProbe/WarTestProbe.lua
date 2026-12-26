WarTestProbe = {}

local logName = "WarTestProbe"
local path = towstring("logs/WarTestProbe.log")
local sequence = 0
local eventSequence = 0

local function write(message)
    TextLogAddEntry(logName, 1, towstring("WTP1|" .. message .. "|END"))
end

local function number(value, scale)
    if type(value) ~= "number" then return "?" end
    return tostring(math.floor(value * scale + 0.5))
end

local function event(kind, first, second, third)
    eventSequence = eventSequence + 1
    write(kind .. "|" .. tostring(eventSequence) .. "|" .. number(first, 1)
        .. "|" .. number(second, 1) .. "|" .. number(third, 1))
end

function WarTestProbe.OnHealth()
    local hp = GameData.Player.hitPoints or {}
    event("hp", hp.current, hp.maximum)
end

function WarTestProbe.OnAction()
    local ap = GameData.Player.actionPoints or {}
    event("ap", ap.current, ap.maximum)
end

function WarTestProbe.OnMorale(percent, level)
    event("morale", percent, level)
end

function WarTestProbe.OnCombat()
    local flag = GameData.Player.inCombat
    if type(flag) == "boolean" then event("combat", flag and 1 or 0)
    else event("combat") end
end

function WarTestProbe.OnTarget(classification, id, targetType)
    -- GetUpdatedTargets consumes the stock target window's update. Use only numeric callback data.
    event("target", classification, id, targetType)
end

local handlers = {
    PLAYER_CUR_HIT_POINTS_UPDATED = "OnHealth",
    PLAYER_MAX_HIT_POINTS_UPDATED = "OnHealth",
    PLAYER_CUR_ACTION_POINTS_UPDATED = "OnAction",
    PLAYER_MAX_ACTION_POINTS_UPDATED = "OnAction",
    PLAYER_MORALE_UPDATED = "OnMorale",
    PLAYER_COMBAT_FLAG_UPDATED = "OnCombat",
    PLAYER_TARGET_UPDATED = "OnTarget",
}

function WarTestProbe.OnStats()
    local player = GameData.Player or {}
    sequence = sequence + 1
    write("stats|" .. tostring(sequence)
        .. "|" .. number(player.dpsValue, 100)
        .. "|" .. number(player.armorValue, 1)
        .. "|" .. number(player.battleLevel, 1)
        .. "|" .. number(player.battleLevelWithRenown, 1))
end

function WarTestProbe.Initialize()
    TextLogCreate(logName, 64)
    TextLogAddFilterType(logName, 1, towstring("Stats"))
    TextLogSetEnabled(logName, true)
    TextLogSetFilterEnabled(logName, 1, true)
    TextLogSetIncrementalSaving(logName, true, path)
    RegisterEventHandler(SystemData.Events.PLAYER_STATS_UPDATED, "WarTestProbe.OnStats")
    for name, handler in pairs(handlers) do
        if SystemData.Events[name] then
            RegisterEventHandler(SystemData.Events[name], "WarTestProbe." .. handler)
        end
    end
    write("ready")
end

function WarTestProbe.Shutdown()
    UnregisterEventHandler(SystemData.Events.PLAYER_STATS_UPDATED, "WarTestProbe.OnStats")
    for name, handler in pairs(handlers) do
        if SystemData.Events[name] then
            UnregisterEventHandler(SystemData.Events[name], "WarTestProbe." .. handler)
        end
    end
    TextLogSetIncrementalSaving(logName, false, path)
    TextLogDestroy(logName)
end
