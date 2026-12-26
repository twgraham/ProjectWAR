<?xml version="1.0" encoding="utf-8"?>
<ModuleFile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
    <UiMod name="WarTestProbe" version="0.2">
        <Author name="ProjectWAR" />
        <Description text="Development only: log player stat changes to logs/WarTestProbe.log." />
        <Files>
            <File name="WarTestProbe.lua" />
        </Files>
        <OnInitialize>
            <CallFunction name="WarTestProbe.Initialize" />
        </OnInitialize>
        <OnShutdown>
            <CallFunction name="WarTestProbe.Shutdown" />
        </OnShutdown>
    </UiMod>
</ModuleFile>
