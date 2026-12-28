# Protocol verification: F_PLAYER_STATS pilot and roadmap

The goal is to run repeatable gameplay scenarios and see **what the original client
understood**. Keep three results separate: server bytes, state reported by the
client, and evidence linking a particular packet to a particular state change.

## Current handoff

| Layer | Status | What it proves |
|---|---|---|
| `SimulatedScenario` | Tested offline | Production session send extension, serializer and TCP transport emit a known 72-byte `0x46` fixture twice with different armor. |
| `GameScenario` | Tested offline | A simulated client logs in through production RPC handlers and enters a ticking region. The test compares initialization packets with a region-thread snapshot. |
| `VisibilityAndTargetingTests` | Tested offline | Creature visibility at the range boundary, removal and reappearance during movement, plus target selection, switching and clearing over TCP. |
| `AutoAttackScenarioTests` | Tested offline | Toggle behavior, melee range and facing, target switching during combat, 32-bit remaining HP, overkill, death notification and attack termination through the production combat path. |
| `AbilityScenarioTests` | Tested offline | Cast validation including dead targets, movement interruption, exact and insufficient AP, cooldown rejection and expiry, automatic melee against a surviving enemy, and lethal casts without a follow-up swing. |
| `WarTestProbe` | Version 0.2 tested under Wine | Stats, HP, AP and target events observed during play. Combat flag and morale pending. |
| `probe.py` | Live and offline tests passed | Decode stats payloads and compare them with client log events. |
| Development capture | Real loopback integration tested | Successful writes from one selected connection. No PostgreSQL diagnostics dependency. |
| Original client verdict | **Armor, DPS, both battle levels and HP boundary confirmed** | Display behavior only. Normal combat now sends full HP. The DPS formula is unresolved. |

Capture is disabled by default. The development probe is independent of
WarTrace, accounts and database persistence.
The pilot uses Fedora and the user's existing Wine/Proton client. Launch and
login stay manual until the user chooses a launch profile and test environment.
Do not automate a live account or save credentials in fixtures.

## Live result: controlled armor check (2026-12-21)

WarTestProbe 0.2 under Wine, original client. The trial compared all 72 payload
bytes at each step and waited for a fresh client event before requesting the next.

| Step | Server wire sequence | Client stats callback | Bytes +4/+5 | Client armor |
|---|---:|---:|---|---:|
| Baseline | 1232 | 3 | `00 02` | 2 |
| Change | 1234 | 4 | `00 03` | 3 |
| Restore | 1236 | 5 | `00 02` | 2 |

Only byte +5 changed. DPS stayed 5.00 and both levels stayed 1. This confirms
the low armor byte and incremental log delivery during play. The high byte was
not varied. The same session recorded two normal stats writes (#102, #111)
around health (#106). HP and AP callbacks reached 500/500 and 250/250;
the first AP callback still had maximum 0. Target callbacks also appeared.
Morale and combat callbacks remain unverified.

## Live result: stats and HP boundary (2026-12-21)

WarTestProbe 0.2, Wine, `WAR.exe` SHA-256
`2948c6cacb3e7a23f8b9b2bee043009e4c425d0c9cc9a747fb29b49afed058d0`.
Each controlled step compared the complete transmitted payload against the
expected bytes and waited for the corresponding fresh addon observation.
The restored stats and health payloads also matched login writes #109 and #104.

| Field (payload offset) | Wire sequences | Lua callback numbers | Observed result |
|---|---|---|---|
| `0x46` DPS +2–3 | 624, 625, 627 | stats 3–5 | `01 F4 → 01 B4 → 01 F4` gave 5.00 → 4.36 → 5.00 |
| `0x46` +6 | 628–630 | stats 6–8 | `battleLevel` 1 → 2 → 1; `battleLevelWithRenown` stayed 1 |
| `0x46` +7 | 631–633 | stats 9–11 | `battleLevelWithRenown` 1 → 2 → 1; `battleLevel` stayed 1 |
| `0x05` +0/+4 | 634 | hp 5–6 | 500/100000 then 70000/100000 |
| `0x14` +4–7 | 635, 636 | hp 7–8 | 65535/100000 then 65536/100000 |
| `0x05` restore | 637 | hp 9–10 | 65536/500 then 500/500 |

Self-targeted `F_HIT_PLAYER` payloads:

```text
00 01 00 01 00 00 FF FF 41 00 00 00
00 01 00 01 00 01 00 00 41 00 00 00
```

Both used 65% at +8. The second current HP value required the high word and
was neither clamped to 65535 nor truncated to zero. This directly exercises the
client's local-player path. It does not establish remote-player display logic.
The first trial split a 32-bit value across the old DTO's `Unknown` and `Health`
words. Both combat paths now use `uint Health`.
`CombatHealthPacketTests` verifies the serialized bytes on either side of the
boundary for both event handlers. The recorded Wine runs predate this refactor.
In both `0x05` writes maximum HP updated before current HP; do not interpret
an intermediate snapshot as a failed final value.

## Record normal gameplay

The controlled experiments above are historical results. The remaining probe is
passive: it cannot inject packets or modify the client display.

Use a dedicated development character. Recording is limited to the first
loopback TCP connection. A second local connection, disconnect, rejected send,
write failure or recorder overflow stops the capture. Start a new server process
and choose a new file for another session. Avoid other clients on this instance.

1. **Restart your normal development WorldServerV2** with its usual dependencies
   and the following environment. Do not start a second server on the same port.
   Use an absolute filename that does not exist, in a private local directory.
   In a shell from the repo root, for example:

   ```bash
   export PROBE_DIR="$(mktemp -d)"
   echo "$PROBE_DIR"
   DOTNET_ENVIRONMENT=Development \
   ProtocolProbe__CaptureFile="$PROBE_DIR/packets.jsonl" \
   dotnet run --project src/WorldServerV2 --no-launch-profile
   ```

   If using an IDE, set the same variables on its launch configuration.
   The host adds environment-specific JSON and user secrets after the default
   environment provider. Check for conflicting `ProtocolProbe` values there.
   Remove `ProtocolProbe__*` overrides after testing. This
   mode does not change the listener address; only loopback is eligible for capture.
2. Start the [client log watcher](#watch-client-events) and log in normally.
   Inspect `packets.jsonl` in the printed directory. For stats (`Opcode` 70),
   compare the `Hex` value with the addon log using `probe.py --payload` as
   shown below. Sequence numbers count successful server writes and are
   independent of addon callbacks. Matching values alone cannot prove causality.
   Keep captures private and delete them after review.

### Implementation notes

- `ProtocolProbeObserver` allowlists outbound stats (`46`), health (`05`),
  hit (`14`), target (`5E`) and combat state (`E4/1A`) in hex. Only the chosen connection's `GameServerFramer`
  observes serialized payloads. The probe copies only allowlisted plaintext,
  keyed by the original frame buffer and range. Encryption modifies that buffer
  in place. A connection-level write event confirms the same buffer in actual
  write order. Success means the stream accepted the bytes; client callbacks
  provide separate evidence of receipt. The probe clears pending entries on
  failure, disconnect or overflow (256 pending frames). No inbound, chat, authentication or key records
  are exported. A bounded channel hands successful write observations to
  `ProtocolProbeWriter`. The JSONL sequence includes unrelated traffic gaps;
  explicit capture failures terminate recording.
- The shipped UI in `interface.myp` entry `0xa6d37a66394837ed` binds current
  and maximum HP/AP events and receives morale percent and tier. Combat flag
  evidence: `0x389d4c551f5f3bb5`. Target callback: `0xadeb59e99767447`.
  `0x4544b7eb569ad7f5` warns that `GetUpdatedTargets` consumes the update;
  the probe uses numeric callback arguments only. A missing or nonnumeric
  field is `?`. Health and AP values are snapshots at callback time and may
  change separately. Morale percent is rounded to an integer.
- Stats retain their v0.1 sequence. Other events share a separate counter:
  `WTP1|kind|seq|a|b|c|END`. `hp`/`ap`: current, max; `morale`: percent,
  tier; `combat`: boolean as 0/1; `target`: classification, ID, type.

### First live result (reported 2026-12-21)

Local `WAR.exe` SHA-256 `2948c6cacb3e7a23f8b9b2bee043009e4c425d0c9cc9a747fb29b49afed058d0`,
WarTestProbe 0.1 (installed files matched the repo). The 302-byte UTF-16LE
log had a BOM, timestamp and `Stats` prefix per line, and CRLF endings.
Sanitized records:

```text
WTP1|ready|END
WTP1|stats|1|500|2|1|1|END
WTP1|stats|2|500|2|1|1|END
```

The watcher started at byte 86, immediately after the ready line. Both subsequent
events reported 5.00 DPS, armor 2 and both battle levels 1. The login pipeline
sends the same stats DTO twice (`PlayerInitPipeline.cs:168,213`), a plausible
explanation awaiting a paired trace. Keep repeated values:
the sequence counts callbacks, not packets. The two equal levels cannot distinguish
their wire offsets. No action timestamps or paired server capture were collected.
The later controlled trials above confirmed incremental delivery during play.

### Watch client events

1. `tools/protocol-verification/WarTestProbe/` contains the two files to install
   under `<game>/Interface/AddOns/WarTestProbe/`. They are already staged in the
   selected local installation. Remove this folder to uninstall, with WAR closed.
2. From the repo root, set `WAR_DIR` to the game directory. Start the watcher
   **before** launching the normal client:

   ```sh
   python3 tools/protocol-verification/probe.py "$WAR_DIR/logs/WarTestProbe.log" --watch --timeout 300
   ```

3. Launch via the usual Wine/Proton route. Check that WarTestProbe is enabled.
   Enter a development character. Look for `WarTestProbe ready`, then `stats #1`.
   Try an equipment change that causes a new `F_PLAYER_STATS` if available.
   Record whether new events arrive during play, on UI reload, or only at exit.
   Verify the output values against the character panel where possible.
4. If the log is missing, inspect the client's addon list and `logs/ui_errors.log`
   locally. Check filename case on Linux. If the log is replaced/truncated, restart
   the watcher. Rerun without `--watch` to inspect saved events. For a different
   encoding or format, preserve a **sanitized marker and encoding sample** before
   changing the parser. Avoid sharing unrelated client logs.
5. A ready marker without stats indicates initialization only. A missing field is
   `unavailable`, never zero. Verify whether `PLAYER_STATS_UPDATED` fires after
   all four UI values are populated. Don't add arbitrary sleeps to hide ordering.

The addon requests incremental saving only for `logs/WarTestProbe.log`. The
64-entry in-game buffer does not guarantee a bounded disk log; remove old test
logs between sessions as needed. It emits no names, character IDs, chat or login data.

### Run without a game or database

For login, world entry, visibility, targeting, auto-attacks, respawns, ability casts and movement:

```sh
dotnet test test/WorldServerV2.Tests --filter FullyQualifiedName~Integration.Gameplay
```

`Integration/Gameplay/GameScenario` starts an isolated host on an ephemeral
loopback port. Each host has one synthetic account, one level-10 character,
one zone, and no external account service or database. The simulated peer
uses cipher 0 and the server's DTO codec. This exercises production dispatch
and region placement; it cannot establish original-client compatibility.

`await scenario.LoginAsync(ct)` waits for both `F_PLAYER_INIT_COMPLETE` and
the server's `WorldEnter` transition. After `S_WORLD_SENT`, it sends
`F_DUMP_STATICS` and a ping. The pong confirms that the synchronous activation
handler has enqueued its command. A subsequent region action reads the player
by the OID from `S_PLAYER_INITTED`. The test checks `Playing`, activation,
position, both OIDs and the two stats payloads. Dispose the scenario after
each test to stop its listener and region thread.

For example, after login:

```csharp
var position = entry.Player.Position;
var oid = await scenario.World.SpawnTrainingDummyAsync(position with { Y = position.Y - 60 }, ct);
var enemy = await scenario.Client.WaitForCreatureAsync(ct);
enemy.Oid.ShouldBe(oid);
var ack = await scenario.Targets.SelectEnemyAsync(enemy, ct);
ack.TargetOid.ShouldBe(oid);
(await scenario.World.ReadPlayerAsync(ct)).TargetOid.ShouldBe(oid);
```

The fixture uses the production entity factory and region placement queue.
Placement can finish before the visibility scan. The simulated client expects
`F_CREATE_MONSTER` followed by `F_OBJECT_STATE` and selects the OID received
over TCP. Exchanges are sequential; unexpected opcodes fail immediately.
The boundary test spawns the out-of-range dummy first and checks the next
create packet and the player's visibility set. The targeting test sends
`F_PLAYER_INFO` and compares both IDs in `F_SET_TARGET` with region snapshots.
Clearing verifies the server's zero target ID. The original client's target
slots, flag semantics and UI behavior remain unverified.

`Movement_LeavingAndReturningToVisibilityRemovesAndRecreatesTheSameCreature`
places a dummy exactly 4,800 units away. The peer selects it, clears the
selection, then moves 100 units away and back using `F_PLAYER_STATE2`.
Each move reaches the region's rescan threshold. The peer expects
`F_REMOVE_PLAYER` on exit and `F_CREATE_MONSTER` plus `F_OBJECT_STATE`
on return. Region reads confirm that the creature remains alive outside
the player's visibility set. The peer can select the same OID again.
The scenario leaves automatic target clearing on range loss untested.

`Moving_players_leaving_range_notify_each_other_once` drives both players
out of range in one region tick. The first rescan removes the pair from
both visibility sets and notifies both active observers. The second scan
must not send a duplicate removal.

### Auto-attacks

The fixture player faces decreasing Y. After the selection above, the dummy
is in melee range and in front of the player:

```csharp
var before = await scenario.World.ReadHealthAsync(oid, ct);
await scenario.Combat.ToggleAutoAttackAsync(ct);
var swing = await scenario.Combat.WaitForSwingAsync(ct);
swing.Hit.Health.ShouldBe(swing.Region.After);
swing.Effect.DamageAmount.ShouldBe(-(int)swing.Region.Damage);
swing.Region.After.ShouldBe(before - Math.Min(before, swing.Region.Damage));
```

`F_SWITCH_ATTACK_MODE` toggles the current state. The test measures HP before
the request because the region dispatches both swing and damage events after
entity updates. A test handler copies caster position, post-hit HP and damage from `AutoAttackDamageDealt`.
For this single attacker without an offhand, each snapshot corresponds in
order to `F_USE_ABILITY`, then `F_OBJECT_DEATH` on a lethal hit, then
`F_CAST_PLAYER_EFFECT` and `F_HIT_PLAYER`. Only combat-state notifications
(`F_UPDATE_STATE/1A`) may intervene between sequences. The default dummy's
wounds modifier keeps remaining HP above 65,535.

The server uses its normal attack timer and random rolls. The test checks
each parry for zero damage and unchanged HP, then checks the first landed
hit against the region's damage and remaining HP. Each exchange has a five-second deadline;
the first hit must land within twelve seconds. A separate out-of-reach
scenario checks toggling and clearing the target without racing a swing.

`Movement_MeleePausesOutOfReachAndResumesWithoutRetoggling` enables attack
once, 600 world units from a visible dummy. The player faces decreasing Y
and has no ranged weapon. The peer sends `F_PLAYER_STATE2` to approach to
60 units, retreats after a landed hit, then approaches again. Every swing
must originate at the close position, including parries. The second hit
uses the remaining HP from the first hit as its starting value.

`Facing_TurningAwayPausesMeleeAndTurningBackResumesWithoutRetoggling`
keeps the dummy 60 units toward decreasing Y. After landing a hit, the
peer sends `F_PLAYER_STATE2` to turn from heading 2048 to 0 at the same
coordinates. Turning back to 2048 resumes swings against the same target
without another toggle. The test checks the full region position, including
heading, for each swing and parry.

After the region confirms the retreat or turn, `WaitPastMeleeIntervalAsync` uses
the production attack interval and region clock. It waits for a tick past
the deadline because region commands run before entity updates. A ping
then detects any queued swing, including one that dealt zero damage.
HP must stay unchanged while the selection and attack remain active.
These discrete updates from the simulated peer do not establish original-client
behavior, continuous movement or the exact boundaries of melee reach and facing.

`SwitchingEnemies_StopsMeleeUntilTheNextToggleHitsOnlyTheNewTarget` keeps
two dummies in front of the player and within melee reach. After a landed
hit, the peer selects the second dummy. While waiting for `F_SET_TARGET`,
this exchange permits only intervening combat-state updates (`F_UPDATE_STATE/1A`).
The handler queues the stop before sending the acknowledgement. A region
snapshot verifies that the second dummy is selected, auto-attack is off
and the attack target is empty.

The peer checks for an unexpected swing over a full attack interval and
verifies both HP values. After a new toggle, every swing and parry must
reference the second dummy. A landed hit reduces only its HP. This records
the V2 server's response to explicit requests; the original client's choice
of requests when switching enemies remains unverified.

`Overkill_AnnouncesDeathOnceAndStopsAttacking` caps the dummy at one HP
before placement. The effect reports the full rolled damage, while the target
loses one HP and the hit packet reports zero HP and zero percent. The test
checks the dead object's ID, then reads region snapshots until the attack
stops (the server checks for death when the next swing is due). The corpse
remains selected. A new toggle must leave attacking disabled. The following
pong bounds the check for duplicate death notifications or additional swings.
These assertions describe server behavior; the original client's death UI
and the meaning of the remaining death packet fields are unverified.

`LethalSwing_RemovesCreatureAndRespawnsAtFullHealth` gives the same dummy a
500 ms respawn delay. The simulated peer sees `F_REMOVE_PLAYER` after the
lethal exchange, then `F_CREATE_MONSTER` and `F_OBJECT_STATE` at 100% HP.
The replacement uses the prototype's health, without the initial one-HP cap.
The observer has stopped attacking and can select it again, even if the
region reuses the released OID.

`CellSpawn_OnlyRespawnsAtConfiguredDeadline` drives region ticks directly
with in-memory cell data. Positive delays run from the death tick. Removal
runs on the following tick so all combat handlers see the original OID.
Two deaths verify that the original placement and overrides survive each
respawn. Zero-delay creatures stay dead. This is V2 server policy; the
loopback test establishes neither original-client corpse timing nor loot UI.

### Single-target ability casts

`AbilityScenarioTests` uses a synthetic career ability, Training Bolt. After
login, place a dummy 600 world units away (inside the spell's 100-foot range
and outside melee reach). Ability damage starts auto-attack, so this distance
keeps a melee swing from changing the HP measurement.

```csharp
var enemy = await scenario.Client.WaitForCreatureAsync(ct);
await scenario.Targets.SelectEnemyAsync(enemy, ct);
await scenario.Abilities.CastAsync(ScenarioWorld.TrainingBolt.Entry, 7, ct);
```

`F_DO_ABILITY` uses the current selection. The server echoes `AbilityGroup`
as the cast sequence. The peer checks the 1,500 ms cast bar, `F_USE_ABILITY`
start and completion, `F_CAST_PLAYER_EFFECT`, `F_HIT_PLAYER` and the 30 s
cooldown timer. The fixture specifies 100 raw damage without defense or
critical rolls. Region snapshots verify the HP change, default 15 AP cost, cleared
active cast and ability cooldown.

`Cast_DamagesSelectedEnemyAndConsumesApOnce` also checks the exact AP
boundary. The fixture player starts with 250 AP. A 250 AP Training Bolt
must finish, deal 100 damage, start its cooldown and leave zero AP.

`Cast_OneApShortRejectsWithoutDamageCostOrCooldown` gives the isolated
host a 251 AP bolt through `CreateData(boltApCost: 251)`. The same in-range
selection must produce `F_USE_ABILITY` cancellation with `NotEnoughAp`,
followed by `F_UPDATE_STATE/1B`. The region must retain the selection,
target HP, player AP and cooldown deadlines, with no active cast or attack.
A ping checks for unexpected follow-up packets. This verifies the server
response to a simulated request; original-client AP checks remain unverified.

`Cast_AbilityCooldownRejectsRecastWithoutCostDamageOrTimerReset` retries
Training Bolt against the same surviving dummy, still outside melee reach.
Both cooldown checks return `AbilityFailure.Cooldown`. The peer waits for
the first hit's `F_OBJECT_STATE`, then uses region snapshots to confirm the
global cooldown has expired while the 30-second ability cooldown is active.
The wait has a five-second deadline.

The retry uses a new sequence number. The peer expects `F_USE_ABILITY`
cancellation with that sequence, caster, target and cooldown reason, then
`F_UPDATE_STATE/1B`. Region snapshots must show unchanged AP, target HP,
cast state, global cooldown and ability expiry tick. A final ping checks
for unexpected packets such as another damage effect or cooldown timer.
This verifies server-side rejection. Whether the original client sends
requests during cooldown remains unverified.

`Cast_AfterCooldownExpiryChargesAndDamagesAgainWithNewDeadline` uses
`GameScenario.CreateAsync(ct, CreateData(boltCooldownMs: 2000))` to shorten
the cooldown for this host only. The region must report an active ability
cooldown after the first hit. The test then waits up to five seconds for
both cooldowns to clear before casting again with a new sequence number
against the same selected dummy.

Each cast consumes 15 AP and deals 100 damage. The dummy starts at 1,000 HP
so the peer can check 90% and 80% in both `F_HIT_PLAYER` and `F_OBJECT_STATE`.
Region reads confirm 900 and 800 HP, and the second cooldown must be active
with a later expiry tick. The test uses the production region clock and
does not reset timers or sleep. It verifies V2 behavior with a simulated peer.

`Cast_InMeleeReachStartsAutoAttackAndReportsEachHitInOrder` places the dummy
60 units away. The peer checks that attacking is off after selection and
casts Training Bolt without sending `F_SWITCH_ATTACK_MODE`. After the bolt's
hit and cooldown packets, it checks the automatic melee sequence against
the same target. Each parry preserves the bolt's remaining HP. The first
landed swing reduces it by the reported damage. The final HP and attack
target must match the region snapshot.

The bolt and swing can both resolve before the region dispatches either
damage event. `DamageDealt` and `AutoAttackDamageDealt` capture current HP,
maximum HP and percentage at each hit. `F_HIT_PLAYER` and `F_PLAYER_HEALTH`
use those values so the bolt packet cannot include later melee damage.
`CombatHealthPacketTests` applies a second hit before dispatch to verify
this independently of random rolls at the 65,535 and 65,536 HP boundary.

`Cast_LethalBoltInMeleeReachAnnouncesDeathOnceWithoutFollowUpSwing` uses
the same 60-unit distance with a temporary dummy at 1 HP (overkill) or
100 HP (exact lethal damage). After `F_USE_ABILITY` completion the peer
expects one `F_OBJECT_DEATH` for that dummy, then `F_CAST_PLAYER_EFFECT`
for the full 100 damage, `F_HIT_PLAYER` at zero HP and zero percent, and
the cooldown timer. The cast costs 15 AP in both cases. The region's
end-of-tick `F_OBJECT_STATE` must also report zero percent for that OID.

The region still shows the selected corpse in view with no active attack
or attack target. The peer waits past a full melee interval and sends a
ping. A second death or any swing before the pong fails the exchange.
This checks V2 server behavior with a simulated peer; the original client's
handling of lethal casts remains unverified.

`Cast_SelectedMeleeCorpseRejectsWithoutCostDamageOrAnotherDeath` kills
a one-HP temporary dummy with melee so Training Bolt remains available.
The peer observes the death and zero HP, then waits for the region to
stop attacking while the corpse stays visible and selected. A ping
separates the melee exchange from the cast request.

With enough AP and both cooldowns clear, the peer casts against the same
OID. It expects `F_USE_ABILITY` cancellation with `TargetDead`, followed by
`F_UPDATE_STATE/1B`. Region snapshots verify unchanged AP, cast state,
cooldowns, selection and zero target HP. A second ping checks for any
unexpected damage or repeat death packet. Whether the original client
would send this request remains unverified.

Before any selection, `CombatService` silently ignores the request. A ping
and region read bound that check. Clearing a selection sets OID zero and
reaches region validation (`InvalidTarget`). A visible enemy 2,400 units
away yields `OutOfRange`. Both failures send cancellation and `F_UPDATE_STATE/1B`
without changing AP, cast state, cooldowns or target HP. These observations
cover the simulated peer; original-client animation and UI remain unverified.

### Movement during a cast

`Cast_TurningPreservesCastThenDisplacementInterruptsWithoutCost` waits for
the cast bar and `F_USE_ABILITY` start before sending any movement. The
longer fixture cast gives the peer time to send two position updates.
`scenario.Movement.SendPositionAsync` converts a position in the login zone
to zone-local coordinates and sends standard `F_PLAYER_STATE2` using the
same LSB-first payload builder as the decoder tests.

1. Turn in place to heading zero. A ping orders the movement handler before
   the region snapshot. The heading changes while the cast and global
   cooldown remain active.
2. Move 12 world units along X. Check `F_USE_ABILITY` cancellation with
   `Interrupted`, the original sequence and target, then `F_UPDATE_STATE/1B`.
   A second ping covers the position command, which the handler queues
   separately after the interruption check.
3. Verify the new position and unchanged selection. The cast and global
   cooldown have cleared, no ability cooldown or auto-attack has started,
   and AP and target HP are unchanged.

Both updates report zero speed. This isolates the server's position check;
the test does not establish how the original client samples movement.

### Packet and addon tests

For the packet fixtures, addon and log watcher:

```sh
dotnet test test/WorldServerV2.Tests --filter FullyQualifiedName~ProtocolVerification --logger 'console;verbosity=detailed'
cd tools/protocol-verification
luajit test_probe.lua
python3 -B -m unittest -v
```

The .NET tests are in `test/WorldServerV2.Tests/Integration/ProtocolVerification`.
The current checkout passed the WorldServerV2, networking and source generator
suites. `LiveProbeTests` uses a simulated TCP peer; the original client is
required for the client log watcher above.

The detailed test logger prints the connection, sequence, opcode, size and hex.
Copy only the hex after `72 bytes:` into `HEX` to decode a packet:

```sh
python3 probe.py --payload "$HEX"
python3 probe.py "$WAR_DIR/logs/WarTestProbe.log" --payload "$HEX" --watch --timeout 60
```

The first fixture is 12.34 DPS, 4660 armor, battle levels 31 and 34. The second
changes only armor to 17185. These are **synthetic inputs**; the loopback test
doesn't deliver them to WAR. The comparison command looks for the first complete
matching event within the observation window. Without `--watch` that includes
historical events. Exit 0 means decoded/displayed or a requested match; 1 means
events but no match; 2 means missing events, bad input or I/O failure. A match
is a diagnostic observation, never an automated live verdict.

### Evidence and assumptions

- [World payload review](World_Payload_Review.md) identifies the executable build
  and UI setters. `+2` is DPS in hundredths, `+4` armor, `+6` battle level,
  `+7` battle level with renown. The Lua probe rounds DPS back to hundredths.
  Keep the packed byte and stat entries outside these assertions for now.
- REA/IDA `ev_5852a13700` found `TextLogCreate`, `TextLogAddEntry`,
  `TextLogSetIncrementalSaving` and errors enforcing Unicode files inside
  the log directory. `ev_52572ee0d5` identifies `SystemData.Directories.AddOnsInterface`.
- Read-only inspection of this installation's `interface.myp` found module
  discovery (`0x1b451d324c461ead`), Lua initialization (`0xecce7a4b03575a5e`),
  custom log creation (`0xafd123231e3f89f5`), incremental saving for UiLog
  (`0x6df82e0fc2d974e2`) and `PLAYER_STATS_UPDATED` (`0xbdb2fa79a4c4147a`).
  These are archive entry hashes. Existing Unicode logs started with `FF FE`.
  No shipped scripts or binaries are needed in the repo.
- Marker format: `WTP1|ready|END` then
  `WTP1|stats|sequence|dpsHundredths|armor|battleLevel|battleLevelWithRenown|END`.
  Sequence is addon-local and resets on initialization. It is unrelated to the
  server's wire sequence. `?` means the UI did not expose a numeric value.

## Roadmap and acceptance criteria

1. **Investigate gameplay formulas.** Preserve the verified field widths and
   byte fixtures when changing DPS or effective-level calculations.
2. **Check client behavior after protocol changes.** Both loopback scenarios
   use a simulated TCP peer. The packet-only scenario uses `TestPacketDispatcher`.
   Use normal development login and the CLI above. Never identify a client by
   a matching value alone.
3. **Verify a target switch during casting.** Start Training Bolt against
   one enemy, select a second enemy after the cast-start packet and compare
   the completion and damage OIDs with both enemies' HP and the player's
   current selection.
4. **Interaction API.** Keep protocol stimuli (`scenario.Player.SendStatsAsync`)
   separate from intended gameplay interactions (`scenario.Targets.SelectEnemyAsync`,
   `scenario.Abilities.CastAsync`) and observations (`scenario.Client.WaitForStatsAsync`).
   `SendStatsAsync`, `SelectEnemyAsync`, `CastAsync` and `SendPositionAsync` exist today. Add each gameplay object alongside its
   first real scenario, with explicit preconditions, cancellation, deadlines and
   failure output. Distinguish scripted server effects, simulated requests and
   actual client UI actions in reports. Confirm supported input automation before
   selecting a desktop driver.
5. **Inspection and replay.** Extend the terminal view to a chronological
   packet/event list with opcode filters, byte offsets, decoded values, write
   status and expected/actual diffs. Export redacted, versioned fixtures with
   build hash and provenance. Keep client-verified fixtures separate from
   synthetic ones. Evaluate WarTrace reuse once live requirements are known.
   Consider native handler emulation only after measuring a real-client baseline.
