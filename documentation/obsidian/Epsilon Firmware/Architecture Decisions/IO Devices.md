Decided 2026-12-25 in a design discussion that started from [[G-code Syntax]]: how fans, LEDs and other pins a machine uses are modelled, so that G-code (`M106`, `M107`) and scripts can use them the same way.

# Summary
**Original question:** should fans and LEDs be generalized into digital and analog I/O devices, with an enum for the device type, to help categorize and filter them in scripts? Should endstops be one too?

**Before:** a [[Pin]] is a board's pin with a name, a direction (`IsOutput`), `IsDigital` and `LiveAdjustable`. [[Led]] is only a name and a pin id, and nothing uses it. There is no fan type. [[Endstop]] and [[ZProbe]] each hold their pin, an `Inverted` flag and a debounce time, and [[Heater]] holds its pin.

**Conclusion:** fans, LEDs, endstops, Z probes and any other pins a machine switches or reads become **generic I/O devices** with a **device type** enum. Pins with special behaviour (heaters and motors) are not I/O devices.

# Decisions

## Generic I/O devices
- An I/O device is a pin the machine reads or drives with no behaviour of its own: digital or analog, input or output.
- Its **device type** only categorizes it, so scripts can find and filter devices ("every fan") and G-code binders can choose among them. It changes nothing about how the device works.
- **The device types to start with:** `Fan`, `Led`, `PushButton`, `Servo`, `Relay`, `Buzzer`, `Endstop`, `ZProbe`, `GeneralOutput` and `GeneralInput`.
- **Records:** an I/O device is a union of four records: `DigitalInput`, `DigitalOutput`, `AnalogInput` and `AnalogOutput`. It is a C# 15 union (`public union IoDevice(DigitalInput, DigitalOutput, AnalogInput, AnalogOutput);`, so `switch` is checked for missing cases); the host moves to .NET 11 for it first (see [[To Do]]). Each record holds only its own settings: the debounce and active level on a digital input, PWM settings (frequency and the like) on an analog output.
- **Built (2026-12-25):** the four records also share an `IIoDevice` interface (key, name and pin), which the union's `Device`, `Key`, `Name` and `Pin` expose; a `DigitalOutput` has an `Inverted` flag too (on when its pin is low). A device holds the machine's copy of its [[Pin]], which must have been added with `AddPinCommand` first, like an endstop's. A C# 15 union isn't a record and has no `==`; `Equals` compares the record it holds.
- **Keys:** every device lives in one dictionary keyed by an `IoDeviceKey(IoDeviceType Type, uint Id)` record struct. Ids are explicit and unique within a type, so there can be fan 0 and LED 0, and every lookup gives both. One dictionary keeps checks that span every device (a pin already in use, mapping a `PIN_CHANGED` report to its device) in one place.
- **G-code addresses one type per command:** `M106 P0` is fan 0. `M42` isn't supported; other outputs get named commands (`SET_RELAY_HIGH`, `BUZZER_ON`).
- `Led` and its `AddLedCommand` are replaced by I/O devices of type LED; fans are I/O devices of type fan.
- Outputs are set with the generic pin output commands (`SetPinOutputImmediateCommand`, `SetPinOutputQueueableCommand`, see [[G-code Syntax]]); `M106` and `M107` become one of these.

## Excluded: pins with special behaviour
- **Heaters:** the board drives the heater's pin itself, with its PID loop and heater checks (`CONFIG_HEATER`). Heaters already refuse pin output commands.
- **Motors:** a stepper's step, direction and enable pins belong to its board stepper (`CONFIG_STEPPER`), so motors are enabled and disabled with their own commands (`M17`, `M18`), which also unhome the axes.
- **Thermistors** are analog inputs, but the board converts them itself (`CONFIG_THERMISTOR`), so they stay [[Thermometer]]s.

## Endstops and Z probes are digital inputs
An endstop's switch is just a digital input; what's special is homing, and that already lives elsewhere: [[EndstopSet]] and `CompositeKinematicSystem.EndstopTargets` say which actuator and axis it homes, and `MoveIntoEndstopsCommand` moves until it triggers. So the pin, its active level (`Inverted`) and its debounce move to a digital input device of type `Endstop` (or `ZProbe`), and [[Endstop]] keeps only what homing needs (min or max, and the input device's key), as [[ZProbe]] keeps its offsets. They refer to the input by its whole `IoDeviceKey`, not only its id, so one input can serve both an endstop and a probe (a probe that also homes Z, like an inductive probe used as the Z endstop); either must be of type `Endstop` or `ZProbe` and not on a live adjustable pin. Two things don't change: the board still stops the stepper itself the moment the input triggers (the host is far too slow for that), and while an input is used for homing or probing it is still readable (`WATCH_PIN`) like any other input.

# Open Questions
- **Fans will need more than a pin:** RepRapFirmware's `M106` has a minimum power, kick-start ("blip") time, PWM frequency and a thermostatic mode (`H`, `T`) that turns a hotend fan on above a temperature, which guards against heat creep. Proposed: those settings go later in a fan-specific record that refers to the I/O device, as [[TempController]] refers to its heater.
	- **Thermostatic mode built (2026-12-29)**, as a property rather than a separate record: an output (`DigitalOutput` or `AnalogOutput`) can have a `TemperatureControl(ThermometerId, OnAbove)` with a `Hysteresis` (5 K by default), which `AddIoDeviceCommand` sends to the board (`CONFIG_TEMPERATURE_FAN`). The board switches it fully on and off itself, whatever it is doing, and saves it with its thermistor so it runs from power-up without the host (see "Temperature controlled fans" in [[Communication Protocol]]). Its thermometer must be on the same board, its pin can't be live adjustable, and the pin output commands refuse it. It isn't restricted to `IoDeviceType.Fan`, since the type only categorizes. Speeds between off and on, and the rest of the fan settings above, are still open.

