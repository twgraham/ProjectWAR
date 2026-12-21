# Protocol verification: F_PLAYER_STATS pilot and roadmap

The goal is to run repeatable gameplay scenarios and see **what the original client
understood**. Keep three results separate: server bytes, state reported by the
client, and evidence linking a particular packet to a particular state change.

## Current handoff

| Layer | Status | What it proves |
|---|---|---|
| `SimulatedScenario` | Tested offline | Production session send extension, serializer and TCP transport emit a known 72-byte `0x46` fixture twice with different armor. |
| `WarTestProbe` | Version 0.2 tested under Wine | Stats, HP, AP and target events observed during play. Combat flag and morale pending. |
| `probe.py` and `trial.py` | Live and offline tests passed | Pair stats and health writes with fresh callbacks by controlled step. |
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
words. The current trial and both combat paths now use `uint Health`.
`CombatHealthPacketTests` verifies the serialized bytes on either side of the
boundary for both event handlers. The recorded Wine runs predate this refactor.
In both `0x05` writes maximum HP updated before current HP; do not interpret
an intermediate snapshot as a failed final value.

## Repeat the controlled trials

Use a dedicated development character. The experiment is limited to the first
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
   ProtocolProbe__ArmorTrial=true \
   ProtocolProbe__FieldTrials=true \
   dotnet run --project src/WorldServerV2 --no-launch-profile
   ```

   If using an IDE, set the same variables on its launch configuration.
   The host adds environment-specific JSON and user secrets after the default
   environment provider. Check for conflicting `ProtocolProbe` values there.
   Omit both trial switches for passive capture.
   Remove `ProtocolProbe__*` overrides after testing. This
   mode does not change the listener address; only loopback is eligible for capture.
2. Launch the client as usual. Once in world, stand idle, wait for initialization
   to settle, and keep the client open. In another terminal, set `PROBE_DIR` to
   the printed directory and `WAR_DIR` to the game installation. Variables set
   in the first terminal are not inherited by a separate terminal. From the repo:

   ```bash
   CAPTURE="${PROBE_DIR:?Set PROBE_DIR in this terminal}/packets.jsonl"
   LOG="${WAR_DIR:?Set WAR_DIR in this terminal}/logs/WarTestProbe.log"
   python3 tools/protocol-verification/trial.py "$CAPTURE" --hex
   python3 tools/protocol-verification/trial.py "$CAPTURE" --armor "$LOG"
   python3 tools/protocol-verification/trial.py "$CAPTURE" --fields "$LOG"
   ```

   `--armor` requests three copies of the last successfully written `0x46`.
   A is unchanged, B flips just the low bit of armor at payload offset 5, and
   A restores all original bytes. For armor 2 expect **2 → 3 → 2**. Only the
   client display changes. No domain entity, equipment or database is modified.
   The server requires `Playing` and accepts empty request markers keyed by
   connection GUID, previous stats wire sequence and phase. It reads no command
   contents. The CLI creates them exclusively and removes them on exit.
   `FieldTrials` is an independent opt-in. `--fields` runs `--dps`, `--battle`,
   `--renown`, then `--health`; each also accepts the log path individually.
   DPS toggles 64 hundredths (XOR `0x40`). Battle trials vary one level by
   one within 1–40. Health requires a fresh full snapshot with positive current
   HP and maximum ≤65535 and the observed runtime OID. It sets 70000/100000,
   exercises the hit boundary, then restores the original HP, AP and morale.
   Use an idle test character: changes are display-only but can trigger UI effects.
3. Each phase requires the exact expected server payload and a fresh matching
   callback within five seconds before advancing. Full HP updates allow a single
   intermediate current/max pair. Competing writes,
   duplicate callbacks in a step, sequence gaps, UI reloads, missing values
   and timeouts are inconclusive. The streams have no common packet ID.
   A successful result does not validate gameplay formulas. Record the CLI
   output and build hash here.
4. If the runner is interrupted, the server attempts to restore the initial
   display after 20 seconds from the start, provided the same session is still
   playing. An intervening normal stats update supersedes the experiment. If
   the process dies or the write fails, relog to resynchronize. Avoid switching
   characters during a trial.

For passive inspection, run `python3 tools/protocol-verification/trial.py "$CAPTURE" --follow "$LOG" --hex`.
This prints recorded and future server writes plus **new** client events until
Ctrl+C or capture stop. The screen shows file arrival order; no clock alignment
or causality is assumed. Keep captures private and delete them after review.

### Implementation notes

- `ProtocolProbeObserver` allowlists outbound stats (`46`), health (`05`),
  hit (`14`), target (`5E`) and combat state (`E4/1A`) in hex. Field trials also
  retain the first two bytes of `88` (runtime OID only); a new initialization
  clears previous snapshots. Only the chosen connection's `GameServerFramer`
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

### Running a live trial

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

```sh
dotnet test test/WorldServerV2.Tests --filter FullyQualifiedName~ProtocolVerification --logger 'console;verbosity=detailed'
cd tools/protocol-verification
luajit test_probe.lua
python3 -B -m unittest -v
```

The .NET tests are in `test/WorldServerV2.Tests/Integration/ProtocolVerification`.
The current checkout passed the WorldServerV2, networking and source generator
suites. `LiveProbeTests` uses a simulated TCP peer; the original client is
required for the manual trial above.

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
2. **Repeat the verified trials after protocol changes.** The current loopback harness
   uses `TestPacketDispatcher` and a stub character service; it cannot log in WAR.
   Use normal development login and the CLI above. Never identify a client by
   a matching value alone.
3. **Repeatable fixtures.** Add a minimal world/character store and real handler
   registration to a dedicated test host. Exercise login through world entry
   before adding combat. Reuse the existing DI and region action boundaries.
   Reset player state and wait for readiness between runs. No dependency on a
   Windows VM unless Wine testing demonstrates a specific blocker.
4. **Interaction API.** Keep protocol stimuli (`scenario.Player.SendStatsAsync`)
   separate from intended gameplay interactions (`scenario.Targets.SelectEnemyAsync`,
   `scenario.Abilities.CastAsync`) and observations (`scenario.Client.WaitForStatsAsync`).
   Only the first method exists today. Add each gameplay object alongside its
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
