> **Being replaced.** This is protocol v1, the version the host code implements today. Its replacement is designed in [[Communication Protocol]] (decided in [[Communication Protocol v2]]) and is built in stages listed in [[To Do]]. Delete this page once stage 3 of that work is done.

This page describes the messages sent between the host ([[EpsilonEngine]]) and the microcontroller boards. The board firmware (C++, not in this repository) must implement it exactly. The command codes are defined in [[CommandCode]].

## Packet Layout
Every message is a [[DataPacket]]:

| Byte | Meaning |
|---|---|
| 0 | Data length: number of bytes after this one (2 to 255) |
| 1 | Sequence number |
| 2 | Command code |
| 3+ | Payload |

All multi-byte numbers are little endian. Unless stated otherwise, doubles are 8 byte IEEE doubles in communication units (mm, mm/s, radians, kelvin, seconds; see `CommunicationUnits`).

## Three Kinds of Commands
Commands from the host fall into three groups, decided by the command code range.

| Range | Kind | Examples |
|---|---|---|
| 1 – 127 | Queued commands | `MOVE`, `MOVE_INTO_ENDSTOPS`, `SET_TIME_SCALE`, `SET_TARGET_TEMP`, `WAIT_FOR_TEMP`, `TURN_HEATER_OFF`, `BLINK_PIN` |
| 128 – 191 | Immediate commands | `EMERGENCY_STOP`, `PAUSE`, `RESUME`, `CLEAR_FAULTS`, `BABYSTEP`, `STATUS_QUERY`, `CLOCK_SYNC_REQUEST`, `SET_TIME_SCALE_NOW`, `SET_TEMPERATURE_OFFSET`, `SET_PIN_OUTPUT`, `RESET` |
| 240 – 255 | Messages from the board | `COMMAND_COMPLETE`, `COMMAND_RESULT`, `BUFFER_BYTES_FREED`, `STATUS_REPORT`, `CLOCK_SYNC_RESPONSE`, `DISPLAY_TEXT`, `ERROR` |

On the host these correspond to [[IScheduledCommand]] (known duration), [[IConditionalCommand]] (unknown duration) and [[IImmediateCommand]].

### Queued Commands
- Stored in the board's command buffer and run in the order received.
- Every queued packet has a unique sequence number (per board, wrapping at 255). The host never has more than 256 packets in flight per board.
- The host inserts a 9 byte **timing header** at the start of the payload ([[CommandTiming]]), so the command's own payload starts at byte 12:

| Byte | Meaning |
|---|---|
| 3 | Timing mode: 0 = `AfterPrevious`, 1 = `AtClock` |
| 4 – 11 | uint64 value in board clock ticks |

  - `AfterPrevious`: start this many ticks after the previous queued command finishes. Used before the clocks are synchronized and while a conditional command is running.
  - `AtClock`: start when the board's clock reaches this tick. If that tick has already passed when the command reaches the front of the queue, start immediately.
- When a command finishes, the board sends either `COMMAND_COMPLETE` (scheduled commands) or `COMMAND_RESULT` (conditional commands) with the same sequence number.
- Buffer space is reported separately with `BUFFER_BYTES_FREED`. The host only sends a queued packet if it believes the whole packet (including the timing header) fits in the buffer.

### Immediate Commands
- Acted on as soon as they are received, even if the command buffer is full. They never enter the buffer.
- No timing header. The sequence number is 0 and is ignored.
- Never answered with `COMMAND_COMPLETE`.

| Code | Name | Payload | Board behaviour |
|---|---|---|---|
| 128 | `EMERGENCY_STOP` | none | Stop all motors, turn heaters off, set pins to safe states, discard the command buffer, report `EmergencyStopped` and ignore queued commands until `CLEAR_FAULTS`. |
| 129 | `PAUSE` | none | Finish the command currently running, discard the rest of the buffer without running it, send `COMMAND_COMPLETE`/`COMMAND_RESULT` for the finished command, then send a `STATUS_REPORT` with state `Paused`. Ignore queued commands until `RESUME`. |
| 130 | `RESUME` | none | Leave the paused state and accept queued commands again. |
| 131 | `CLEAR_FAULTS` | none | Leave the `EmergencyStopped`, `Faulted` or `Paused` state with an empty command buffer. |
| 132 | `BABYSTEP` | actuator id (uint32), 1 byte (1 = linear), offset (double) | Shift the actuator by the offset on top of whatever it is running. |
| 133 | `STATUS_QUERY` | none | Send a `STATUS_REPORT`. |
| 134 | `CLOCK_SYNC_REQUEST` | none | Reply with `CLOCK_SYNC_RESPONSE` as quickly as possible. |
| 135 | `SET_TIME_SCALE_NOW` | k (float), ramp rate (float, k per second), uint64 start tick (0 = on arrival) | Starting at the start tick, ramp the virtual clock rate toward k at the ramp rate. See [[#Virtual Clock]]. |
| 136 | `SET_TEMPERATURE_OFFSET` | temperature controller id (uint32), offset (float, kelvin), max target (float, kelvin) | Replace the controller's offset. While its heater is on, add the offset to its target and to `WAIT_FOR_TEMP` ranges, clamping the target to the max. |
| 137 | `SET_PIN_OUTPUT` | 1 byte pin id, value (float, 0 to 1) | Set the output pin now. A queued command that writes the pin later overrides it. |
| 138 | `RESET` | none | Return to the state after power-up: stop motors, turn heaters off, discard the command buffer and all configuration, leave any fault or paused state and clear the communication-timeout flag. The board may choose a new restart id. |

Because the board doesn't send `BUFFER_BYTES_FREED` for commands it discards (pause, emergency stop, fault), the host resets its buffer count to zero in those cases.

## Messages From the Board

| Code | Name | Payload |
|---|---|---|
| 248 | `CLOCK_SYNC_RESPONSE` | uint64 board clock ticks, read as close to sending as possible; optionally uint32 restart id and 1 byte flags (bit 0: the communication timeout fired) |
| 249 | `STATUS_REPORT` | 1 byte state (0 `Running`, 1 `Paused`, 2 `EmergencyStopped`, 3 `Faulted`), 1 byte flag (1 if any queued command has finished), 1 byte sequence number of the last finished queued command |
| 250 | `COMMAND_RESULT` | 1 byte status (0 `Success`, 1 `TimedOut`, 2 `Failed`), uint64 completion tick, command specific data |
| 251 | `BUFFER_BYTES_FREED` | uint32 number of buffer bytes freed |
| 253 | `DISPLAY_TEXT` | ASCII text |
| 254 | `ERROR` | 1 byte [[BoardErrorCode]], optionally uint32 line number and file name |
| 255 | `COMMAND_COMPLETE` | optionally uint64 completion tick |

The sequence number of `COMMAND_COMPLETE` and `COMMAND_RESULT` must be the sequence number of the queued packet that finished.

If the board stops on its own (for example a hardware emergency stop button), it should send a `STATUS_REPORT` with `EmergencyStopped` or `Faulted`. The host then stops the machine queue (and forwards the emergency stop to the other boards).

If a conditional command fails (`TimedOut` or `Failed`), the board should discard the rest of its buffer and enter the `Faulted` state. The host pauses the other boards and waits for the user to clear faults.

## Clock Synchronization
The board keeps a free-running 64-bit tick counter at its `Board.ClockFrequency`. The host sends `CLOCK_SYNC_REQUEST` about every second (faster at first) and estimates the board clock from the replies (see `ClockSync`). Once a board is synchronized, queued commands use `AtClock` timing so commands that span several boards start at the same moment.

## Losing the Host
Clock sync requests are the host's heartbeat (about one per second). Once a board has answered one, the host declares it lost if nothing arrives from it for 5 s, and also whenever a send to it fails. A board that never answers clock sync can only be found lost by a failed send.

- **Restart id:** a number the board picks at power-up (for example from a counter in flash, or random) and reports in every `CLOCK_SYNC_RESPONSE`. A different id tells the host the board rebooted and lost its configuration.
- **Board-side hold:** if a board hears nothing from the host for 5 minutes, it shuts down safely (heaters off, motors off), discards its command buffer and sets the communication-timeout flag until `RESET`. Until then it keeps its heaters, motor positions and configuration.
- **Host side:** a lost board stops its machine (`CommunicationFailed`); the other boards are paused and keep their heaters and positions. The host polls the lost board with `CLOCK_SYNC_REQUEST` every second. If the board has been lost for 5 minutes, the host sends `EMERGENCY_STOP` to the machine's other boards.
- **Reconnecting:** the host sends `PAUSE` to the returning board so it discards anything still buffered. If the board rebooted, its timeout fired or the host's hold expired, the host rebuilds the machine: `RESET` to every board, then the machine's setup again. Otherwise the user clears faults; if commands were running when the board was lost, all axes must be homed again.

## Virtual Clock
Each board runs its queued schedule (`AtClock` start ticks and the step times inside commands) on a **virtual clock** that advances at rate k (0.1 to 1) relative to its real tick counter. k is 1 unless the user slowed the machine down. Changes of k are ramped at the given rate, never jumped, because a jump in speed would need infinite acceleration. Every board receives the same changes at the same virtual ticks, so multi-board motion stays in step: `SET_TIME_SCALE_NOW` carries a shared start tick (converted to each board's clock by the host), and `SET_TIME_SCALE` starts where it is scheduled in the queue.

Only motion durations scale. Heaters, timeouts (including `MOVE_INTO_ENDSTOPS` and `WAIT_FOR_TEMP` timeouts), clock sync replies and the board's communication timeouts use real time. Completion ticks are reported in real ticks.

A board returns k to 1 whenever it discards its command buffer (`PAUSE`, `EMERGENCY_STOP`, a fault, `CLEAR_FAULTS`).

## Command Payloads

### `SET_TIME_SCALE` (3)
Payload (after the timing header): k (float), ramp rate (float, k per second).

Starts ramping the virtual clock toward k when the command starts. It takes no time itself. The host queues it with k = 1 in front of the first move replanned after a speed change.

### `MOVE_INTO_ENDSTOPS` (2)
Payload (after the timing header): timeout (double, seconds), 1 byte entry count, then for each endstop:
1 byte endstop pin id, 1 byte inverted flag, actuator id (uint32), 1 byte (1 = linear actuator), 1 byte direction (0 negative, 1 positive), homing speed (double).

The board moves each actuator in its direction at its homing speed until its endstop triggers, or fails with `TimedOut`.

Result data: 1 byte entry count, then for each endstop: 1 byte pin id, 1 byte (1 if triggered).

### `WAIT_FOR_TEMP` (21)
Payload: 1 byte thermometer pin id, min temp (double, kelvin), max temp (double, kelvin), timeout (double, seconds).

The board waits until the thermometer reads between min and max, or fails with `TimedOut`. Queued commands after it wait in the buffer until it finishes.

Result data: optionally the measured temperature (double, kelvin).

### `SET_TARGET_TEMP` (20)
Payload: target temperature (double, kelvin).

Also turns the heater on (see `TURN_HEATER_OFF`). Note: the payload doesn't say which temperature controller it is for yet.

### `TURN_HEATER_OFF` (22)
Payload: temperature controller id (uint32).

Turns the controller's heater off until the next `SET_TARGET_TEMP`. Off is not a target of 0 °C. Temperature offsets don't apply while it is off.

### `BLINK_PIN` (100)
Payload: 1 byte pin id, uint32 blink count, high time (float, seconds), low time (float, seconds).
