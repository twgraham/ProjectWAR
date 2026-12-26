# WorldServerV2 payload review: combat, stats and time

Static comparison of ten server-to-client opcodes with the x86 `WAR.exe` open in
IDA (SHA-256 `2948c6cacb3e7a23f8b9b2bee043009e4c425d0c9cc9a747fb29b49afed058d0`).
The initial review was static. [Subsequent Wine trials](Protocol_Verification.md)
confirmed the armor, DPS and battle-level field mappings and the local player's
HP transition across 65535 in `F_HIT_PLAYER`. Offsets are decimal from the first
payload byte. Multibyte integers below are big-endian. Addresses are virtual
addresses in this build. `ev_…` prefixes identify REA records.

## How to reproduce the mapping

At `0x4AE6BE–0x4AE6D9` the caller subtracts **one** from the opcode before
passing the switch index. At `0x4C30DB` the dispatcher indexes a byte table at
`0x4C56FA`, then jumps through `0x4C5482` using that byte. For example, `0x46`
uses index 69 and reaches `0x4C3918`, which labels the stream `F_PLAYER_STATS`.
Using the opcode directly lands on `F_MONSTER_STATS`. The cases convert fields
in place before calling the handlers. Check register arguments in assembly:
the decompiler omitted the current-HP argument to `0x51FACE`.
Evidence: `ev_b0d4982dca`, `ev_28a04531c0`, `ev_7631e0dc75`.

Server references below are relative to `src/WorldServerV2`. The DTOs live in
`Network/Dtos`. `SerializerCodeGenUtilities.cs:182–184` in the RPC generator
selects the ordinary integer writers by default; `BinaryPacketSerializer.cs:1036–1054`
in the network library writes those in big-endian order. No shared serializer
change is indicated by these findings.

## Corrections with observable value differences

### 0x14 F_HIT_PLAYER — current HP is a u32

`0x4C3311` converts words at +0 and +2 and a dword at +4. `0x4DBC75`
compares +2 with the local OID. On a match it loads +4 into EAX and the stored
maximum into ECX. `0x51FACE` publishes these as `hitPoints.current` and
`hitPoints.maximum`. The separate byte at +8 updates the target percentage.
Evidence: `ev_7699d66135`, `ev_1ca6c63c75`, `ev_5cc9bc894b`.

`HitPlayerResponse.Health` is now a `uint`. Both ability and auto-attack
paths in `RegionHandlers/CombatRegionHandler.cs` forward current HP directly.
The three trailing bytes are unchanged. This preserves the
12-byte payload and all current values through 65,535. For caster `0x1234`,
target `0x5678`, HP 70,000 and 50%, expect
`12 34 56 78 00 01 11 70 32 00 00 00`. Both combat paths have TCP regression tests.

### 0x46 F_PLAYER_STATS — DPS, packed fields and battle levels

`0x4DD3E5` reads an eight-byte header. The downstream UI keys resolve several
ambiguous fields in `PlayerStatsResponse` and `Services/PlayerInitPipeline.cs:229–239`.

| Offset | Client interpretation | Evidence |
|---|---|---|
| 0 | Entry count; loop reads ID and value, accepting IDs 1–21 | `0x4DD45D`, `ev_9c3e170f1b` |
| 1 | Packed byte: `b & 7`, `(b & 0x18) >> 3`, `(b & 0x20) >> 5` | `0x529CBE`, `ev_00e206877a`; image bytes at `0xB685BC`: `07 00 18 03 20 05` |
| 2–3 | u16 × 0.01 → `GameData.Player.dpsValue` | `0x51FCBB`, `ev_d5766dd036`; float at `0xAE5AB4` |
| 4–5 | u16 → `armorValue` | `0x51FC95`, `ev_fc9cb37ca4` |
| 6 | `battleLevel` | `0x52742E`, `ev_5b9b2c6be2` |
| 7 | `battleLevelWithRenown` | `0x5274F7`, `ev_cbd53b1738` |

`DpsHundredths` is now a `ushort` defaulting to 500 for byte parity.
The login pipeline still supplies **5.00 DPS** and initializes `BattleLevel`
and `BattleLevelWithRenown` to character level. Gameplay formulas need
independent verification. Preserve the current low bits of `TacticSlots`; the meanings of the
three packed groups remain open. The loop stops by count; it does not establish
that the trailing zero is a required terminator.

### 0xD6 F_SET_TIME — two u32 values

`0x4C4CEC` swaps two dwords. `0x4C9951` converts the first to unsigned numeric
time and multiplies by 0.001 (float at `0xA6AA20`); the second is converted
without that scale. A later zone lookup can override the first value.
Evidence: `ev_f0046c21ac`.

`Network/Handlers/CharacterHandler.cs:86` truncates seconds divided by 65.5;
`SetTimeResponse` appends a zero word. The resulting first value is
`floor(seconds / 65.5) * 65536`, with jumps of 65.536 seconds. If UTC
time-of-day remains the intended source, send `uint` milliseconds directly.
For 00:01:00 and rate 1, expect `00 00 EA 60 00 00 00 01`. The client
conversion alone does not establish the desired epoch or game-day duration.

### 0x7E F_SET_ABILITY_TIMER — shared discriminator and duration

`0x4C3FC5` swaps +0 (u16), +4 (u32), +8 (u16). `0x4C816D` branches on
**byte +2**: 0 for the ordinary cooldown path, 1 for the cast path, 2 for
the path used by V2 morale cooldowns. Byte +3 is a bitmask. For example,
`0x4C8339` tests bits 1 and 0 together before using +10 with a positive
duration. With bit `0x04`, +8 goes through object lookup. Its interpretation
depends on the path. Evidence: `ev_141297922f`.

Keep the separate factories in `SetAbilityTimerResponse.cs`, but document
the common layout. `Flags = 0x0200` emits kind 2 and flags 0. Replace
`Pad1 | Duration` with a single `uint DurationMs` and remove the narrowing
cast in `CombatRegionHandler.cs:93`. Test a 70,000 ms cast, entry `0x1234`,
sequence 5: `00 01 01 01 00 01 11 70 12 34 05 00`. Current small timers
already encode correctly. The client does not establish that +0 must be 1
for all cast paths.

## Layout and semantics to preserve or refine

| Opcode | Static observations and recommendation | REA evidence |
|---|---|---|
| `0x05 F_PLAYER_HEALTH` | `0x4C58C1` converts two u32 and four u16. `0x4DBBB0` uses current/max HP, current/max AP and a final current/max ratio. Keep `PlayerHealthResponse` widths and order. | `ev_e4968f0b9d`, `ev_f19bddc189`, `ev_1ca6c63c75` |
| `0x5E F_SET_TARGET` | `0x4DC877` resolves the actor at +2. At +4, `0x01` writes one target slot, `0x02` another, `0x04` forces the target to zero. Local clear calls `0x51F502`; otherwise the local path still attempts target lookup. `Network/Handlers/CombatHandler.cs:99` emits only 0/1. Use flags and test explicit clear. Zero skips both slot writes; the friendly/enemy mapping needs a trace before changing it. | `ev_879285d3ea`, `ev_4ab19db5cc`, `ev_3d3a92b150` |
| `0xDA F_USE_ABILITY` | `0x4C657F` converts u32 +0, u16 +4/+6/+8 and **two u16** +12/+14. State +10 and sequence +16 are read at `0x4C748B`. `0x527689` can copy 20 bytes. `0x55633B` uses the low word of the converted first dword and branches on nonzero +12. Keep the ability ID in the low word. Model +12 separately from +14; `CastStarted` currently spills durations above 65,535 into +12. Test the boundary before choosing overflow behavior. State 3 also has explicit routing. | `ev_315ce6b814`, `ev_70a046458b`, `ev_a5a778ca13`, `ev_309b4a7532` |
| `0xE4 F_UPDATE_STATE` | `0x4C4EFC` starts the variable stream at +8. `0x4D7E44` case `0x1A` tests +3 against 1. In `0x1B`, +3 equal to 1 resolves +6 as an object ID; otherwise the release branch at `0x4D8FBC` ignores +6. `CastCompletionResponse.Create` sends +3 zero. Avoid documenting +6 as a required ability ID for release. Consolidate the two factories after checking the 10/11-byte tails against captures. | `ev_49e44c167d` |
| `0x0A F_OBJECT_DEATH` | `0x4C3225` converts u16 +0/+4 and u32 +8. `0x4DB509` selects a path by bit 0 of +2. `0x508C6B` reads +3 and +8. Split `ObjectDeathResponse.Padding` into two reserved bytes and a u32 of unknown meaning, retaining zeros. Killer semantics at +4 remain unverified. | `ev_702bad402c`, `ev_1da6739d1e` |
| `0x1E F_MAX_VELOCITY` | `0x4DCF59` scales u16 +0 by 0.01 and tests +2 for zero. It does not read +3. Keep the fourth byte for compatibility; `SpeedPercent` is unconfirmed. | `ev_a331ea2b72` |

These are suggested serializer fixtures and follow-up observations. They were
not run against a live client. No inference about minimum legal packet lengths
should be drawn from the last field used by one handler.
