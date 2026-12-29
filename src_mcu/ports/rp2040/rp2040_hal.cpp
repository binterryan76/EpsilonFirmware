/// @file
/// The Hal for RP2040 boards (BTT SKR Pico), on the Pico SDK.

#include "epsilon/hal.hpp"

#include <array>
#include <cstring>

#include "rp2040_steppers.hpp"

#include "epsilon/settings.hpp"

#include "hardware/adc.h"
#include "hardware/flash.h"
#include "hardware/gpio.h"
#include "hardware/uart.h"
#include "pico/bootrom.h"
#include "pico/flash.h"
#include "pico/rand.h"
#include "pico/time.h"
#include "pico/unique_id.h"
#include "tusb.h"

namespace
{
    using epsilon::hal::PinInfo;
    using enum epsilon::hal::PinCapability;

    /// Every GPIO can be a digital input or output and drive a PWM slice; GPIO26 to GPIO29 also reach the ADC.
    constexpr std::uint8_t DIGITAL = DIGITAL_INPUT | DIGITAL_OUTPUT | PWM;

    /// The RP2040's pins, by GPIO number. Which of them the SKR Pico wires to its connectors is in the board's
    /// schematic (and the Obsidian notes); the host's scripts name them.
    constexpr std::array<PinInfo, 30> PINS{{
        {"GPIO0", DIGITAL}, {"GPIO1", DIGITAL}, {"GPIO2", DIGITAL}, {"GPIO3", DIGITAL}, {"GPIO4", DIGITAL},
        {"GPIO5", DIGITAL}, {"GPIO6", DIGITAL}, {"GPIO7", DIGITAL}, {"GPIO8", DIGITAL}, {"GPIO9", DIGITAL},
        {"GPIO10", DIGITAL}, {"GPIO11", DIGITAL}, {"GPIO12", DIGITAL}, {"GPIO13", DIGITAL}, {"GPIO14", DIGITAL},
        {"GPIO15", DIGITAL}, {"GPIO16", DIGITAL}, {"GPIO17", DIGITAL}, {"GPIO18", DIGITAL}, {"GPIO19", DIGITAL},
        {"GPIO20", DIGITAL}, {"GPIO21", DIGITAL}, {"GPIO22", DIGITAL}, {"GPIO23", DIGITAL}, {"GPIO24", DIGITAL},
        {"GPIO25", DIGITAL}, {"GPIO26", DIGITAL | ANALOG_INPUT}, {"GPIO27", DIGITAL | ANALOG_INPUT},
        {"GPIO28", DIGITAL | ANALOG_INPUT}, {"GPIO29", DIGITAL | ANALOG_INPUT},
    }};

    /// The baud rate a host sets to reboot the board into its USB bootloader (BOOTSEL), so it can be flashed without
    /// pressing the button: the Arduino and Pico SDK convention, which picotool and many uploaders use.
    constexpr std::uint32_t BOOTLOADER_BAUD_RATE = 1200;

    /// The saved settings live in the flash's last sector, far past the program.
    constexpr std::uint32_t SETTINGS_OFFSET = PICO_FLASH_SIZE_BYTES - FLASH_SECTOR_SIZE;
    static_assert(epsilon::settings::MAX_BYTES <= FLASH_PAGE_SIZE, "The settings must fit one flash page");

    /// How long flash_safe_execute() may wait for core 1 to step out of the way, in milliseconds.
    constexpr std::uint32_t FLASH_LOCKOUT_TIMEOUT_MS = 100;

    /// One flash page of settings to write, padded with 0xFF.
    struct SettingsWrite
    {
        std::array<std::uint8_t, FLASH_PAGE_SIZE> page{};
    };

    /// Erases the settings sector and writes the page. Runs with interrupts off and core 1 locked out, so it must not
    /// touch flash itself: the SDK's flash functions run from RAM.
    /// @param parameter The SettingsWrite.
    void write_settings(void* parameter)
    {
        const auto* write = static_cast<const SettingsWrite*>(parameter);
        flash_range_erase(SETTINGS_OFFSET, FLASH_SECTOR_SIZE);
        flash_range_program(SETTINGS_OFFSET, write->page.data(), write->page.size());
    }

    /// GPIOs set up as outputs (bit n is GPIOn).
    std::uint32_t output_pins = 0;

    /// GPIOs set up as inputs.
    std::uint32_t input_pins = 0;

    /// The first GPIO that reaches the ADC (GPIO26 is ADC input 0, up to GPIO29, input 3).
    constexpr std::uint8_t FIRST_ADC_PIN = 26;

    /// ADC samples averaged in each read_analog(), which smooths the RP2040 ADC's noise and its errors at a few codes.
    constexpr unsigned ADC_OVERSAMPLES = 4;

    /// GPIOs set up for the ADC.
    std::uint32_t analog_pins = 0;

    /// GPIOs given to a hardware UART for stepper drivers; write_digital() leaves them alone.
    std::uint32_t uart_pins = 0;

    /// The rate each hardware UART (uart0, uart1) was opened at, or 0 if it isn't open.
    std::array<std::uint32_t, 2> uart_baud_rates{};

    /// The hardware UART a GPIO reaches: GPIO0/1 uart0, 4/5 uart1, 8/9 uart1, 12/13 uart0, and so on, every 4 pins
    /// alternating in pairs of pairs.
    /// @param gpio The GPIO.
    /// @return 0 or 1.
    unsigned uart_index(std::uint8_t gpio)
    {
        return ((gpio + 4u) / 8u) % 2u;
    }

    /// The hardware UART for a driver UART's send pin.
    /// @param tx_pin The send pin.
    /// @return The UART, or null if the pin isn't an open UART's send pin.
    uart_inst_t* driver_uart(std::uint8_t tx_pin)
    {
        if (tx_pin >= 30 || (uart_pins & (1u << tx_pin)) == 0 || uart_baud_rates[uart_index(tx_pin)] == 0)
        {
            return nullptr;
        }
        return UART_INSTANCE(uart_index(tx_pin));
    }
}

extern "C"
{
    /// TinyUSB: the host changed the serial port's settings. 1200 baud reboots into the USB bootloader.
    /// @param itf The CDC interface.
    /// @param line_coding The new settings.
    void tud_cdc_line_coding_cb(std::uint8_t itf, const cdc_line_coding_t* line_coding)
    {
        (void)itf;
        if (line_coding->bit_rate == BOOTLOADER_BAUD_RATE)
        {
            reset_usb_boot(0, 0);
        }
    }

    /// TinyUSB: the host opened or closed the serial port (DTR). Bytes left over from an earlier connection are
    /// dropped, so a new host starts from a clean stream; the link resends anything that mattered.
    /// @param itf The CDC interface.
    /// @param dtr True if the host opened the port.
    /// @param rts The RTS line (unused).
    void tud_cdc_line_state_cb(std::uint8_t itf, bool dtr, bool rts)
    {
        (void)itf;
        (void)rts;
        if (dtr)
        {
            tud_cdc_read_flush();
            tud_cdc_write_clear();
        }
    }
}

namespace epsilon::hal
{
    void init()
    {
        // USB device mode on the RP2040's only USB port; enumeration happens in tud_task(), called from
        // read_from_host().
        tusb_init();
        adc_init();
        // Core 1 feeds the steppers' PIO state machines.
        rp2040::start_steppers();
    }

    const char* board_name()
    {
        return "BTT SKR Pico";
    }

    std::size_t unique_id(std::span<std::uint8_t> buffer)
    {
        // The flash chip's 64-bit unique id.
        pico_unique_board_id_t id{};
        pico_get_unique_board_id(&id);
        const std::size_t count = buffer.size() < PICO_UNIQUE_BOARD_ID_SIZE_BYTES ? buffer.size() : PICO_UNIQUE_BOARD_ID_SIZE_BYTES;
        for (std::size_t i = 0; i < count; ++i)
        {
            buffer[i] = id.id[i];
        }
        return count;
    }

    std::span<const PinInfo> pins()
    {
        return PINS;
    }

    std::uint64_t ticks()
    {
        // The RP2040's 64-bit timer counts microseconds.
        return time_us_64();
    }

    std::uint32_t ticks_per_second()
    {
        return 1'000'000;
    }

    std::size_t read_from_host(std::span<std::uint8_t> buffer)
    {
        // The core calls this every poll, so TinyUSB's events (enumeration, transfers) are handled here too.
        tud_task();
        if (!tud_cdc_connected())
        {
            return 0;
        }
        return tud_cdc_read(buffer.data(), static_cast<std::uint32_t>(buffer.size()));
    }

    std::size_t write_to_host(std::span<const std::uint8_t> bytes)
    {
        // With no host listening the bytes are dropped, as a broken wire would; the link resends them later.
        if (!tud_cdc_connected())
        {
            return bytes.size();
        }
        const std::uint32_t written = tud_cdc_write(bytes.data(), static_cast<std::uint32_t>(bytes.size()));
        tud_cdc_write_flush();
        return written;
    }

    std::uint32_t random_u32()
    {
        // The SDK mixes the ring oscillator, the timer and other entropy sources.
        return get_rand_32();
    }

    bool read_digital(std::uint8_t pin)
    {
        if (pin >= PINS.size())
        {
            return false;
        }
        // A pin is set up as an input (no pull) the first time it is read, unless it is already an output, which
        // reads back its own level. Endstop connectors on the SKR Pico have their own pull-ups.
        const std::uint32_t mask = 1u << pin;
        if (((output_pins | input_pins) & mask) == 0 && !rp2040::owned_by_steppers(pin))
        {
            gpio_init(pin);
            gpio_set_dir(pin, GPIO_IN);
            input_pins |= mask;
        }
        return gpio_get(pin);
    }

    void write_digital(std::uint8_t pin, bool high)
    {
        // Step and direction pins that have stepped belong to their PIO state machine, which keeps the step pin low
        // between steps and sets the direction with each one.
        if (pin >= PINS.size() || rp2040::owned_by_steppers(pin) || ((uart_pins | analog_pins) & (1u << pin)) != 0)
        {
            return;
        }
        // A pin is set up as an output (starting low) the first time it is written.
        const std::uint32_t mask = 1u << pin;
        if ((output_pins & mask) == 0)
        {
            gpio_init(pin);
            gpio_put(pin, false);
            gpio_set_dir(pin, GPIO_OUT);
            output_pins |= mask;
            input_pins &= ~mask;
        }
        gpio_put(pin, high);
    }

    bool driver_uart_open(std::uint8_t tx_pin, std::uint8_t rx_pin, std::uint32_t baud_rate)
    {
        // A hardware UART's TX pins are GPIO 0, 4, 8, ... and its RX pins the GPIO after each (SKR Pico: GPIO8 and
        // GPIO9 on uart1, joined to every driver's PDN_UART through a 1 kOhm resistor on TX).
        if (tx_pin >= 30 || rx_pin >= 30 || tx_pin % 4 != 0 || rx_pin % 4 != 1 || uart_index(tx_pin) != uart_index(rx_pin) ||
            baud_rate == 0)
        {
            return false;
        }
        const unsigned index = uart_index(tx_pin);
        if (uart_baud_rates[index] == baud_rate && (uart_pins & (1u << tx_pin)) != 0 && (uart_pins & (1u << rx_pin)) != 0)
        {
            return true;
        }
        uart_inst_t* uart = UART_INSTANCE(index);
        uart_init(uart, baud_rate);
        uart_set_format(uart, 8, 1, UART_PARITY_NONE);
        uart_set_fifo_enabled(uart, true);
        gpio_set_function(tx_pin, GPIO_FUNC_UART);
        gpio_set_function(rx_pin, GPIO_FUNC_UART);
        gpio_pull_up(rx_pin);
        uart_pins |= (1u << tx_pin) | (1u << rx_pin);
        output_pins &= ~((1u << tx_pin) | (1u << rx_pin));
        input_pins &= ~((1u << tx_pin) | (1u << rx_pin));
        uart_baud_rates[index] = baud_rate;
        return true;
    }

    std::size_t driver_uart_write(std::uint8_t tx_pin, std::span<const std::uint8_t> bytes)
    {
        uart_inst_t* uart = driver_uart(tx_pin);
        if (uart == nullptr)
        {
            return 0;
        }
        std::size_t written = 0;
        while (written < bytes.size() && uart_is_writable(uart))
        {
            uart_putc_raw(uart, static_cast<char>(bytes[written]));
            ++written;
        }
        return written;
    }

    std::size_t driver_uart_read(std::uint8_t tx_pin, std::span<std::uint8_t> buffer)
    {
        uart_inst_t* uart = driver_uart(tx_pin);
        if (uart == nullptr)
        {
            return 0;
        }
        std::size_t read = 0;
        while (read < buffer.size() && uart_is_readable(uart))
        {
            buffer[read] = static_cast<std::uint8_t>(uart_getc(uart));
            ++read;
        }
        return read;
    }

    std::uint16_t read_analog(std::uint8_t pin)
    {
        if (pin < FIRST_ADC_PIN || pin >= PINS.size())
        {
            return 0xFFFF;
        }
        // The pin is given to the ADC (digital input and pulls off) the first time it is read. The SKR Pico's
        // thermistor inputs have a 4.7 kOhm pull-up to the ADC's 3.3 V reference.
        const std::uint32_t mask = 1u << pin;
        if ((analog_pins & mask) == 0)
        {
            adc_gpio_init(pin);
            analog_pins |= mask;
            output_pins &= ~mask;
            input_pins &= ~mask;
        }
        adc_select_input(pin - FIRST_ADC_PIN);
        std::uint32_t sum = 0;
        for (unsigned i = 0; i < ADC_OVERSAMPLES; ++i)
        {
            sum += adc_read(); // 12 bits, about 2 us each
        }
        return static_cast<std::uint16_t>(sum * 65535u / (4095u * ADC_OVERSAMPLES));
    }

    void step(std::uint8_t step_pin, std::uint8_t dir_pin, bool dir_high, std::uint64_t tick)
    {
        // A PIO state machine makes the step at its tick (rp2040_steppers.cpp).
        rp2040::queue_step(step_pin, dir_pin, dir_high, tick);
    }

    std::uint32_t step_lead_us()
    {
        return rp2040::STEP_LEAD_US;
    }

    std::size_t load_settings(std::span<std::uint8_t> buffer)
    {
        // Flash is mapped at XIP_BASE; an erased sector reads as 0xFF, which the core rejects.
        const std::size_t count = buffer.size() < epsilon::settings::MAX_BYTES ? buffer.size() : epsilon::settings::MAX_BYTES;
        std::memcpy(buffer.data(), reinterpret_cast<const void*>(XIP_BASE + SETTINGS_OFFSET), count);
        return count;
    }

    bool save_settings(std::span<const std::uint8_t> bytes)
    {
        if (bytes.size() > FLASH_PAGE_SIZE)
        {
            return false;
        }
        static SettingsWrite write{};
        write.page.fill(0xFF);
        std::memcpy(write.page.data(), bytes.data(), bytes.size());
        // Erasing takes about 50 ms, with interrupts off and core 1 parked in RAM (it called
        // flash_safe_execute_core_init()). The core only saves with the steppers at rest.
        if (flash_safe_execute(write_settings, &write, FLASH_LOCKOUT_TIMEOUT_MS) != PICO_OK)
        {
            return false;
        }
        return std::memcmp(reinterpret_cast<const void*>(XIP_BASE + SETTINGS_OFFSET), write.page.data(), bytes.size()) == 0;
    }

    void trace_message(std::span<const std::uint8_t> message, bool queued)
    {
        // Only the desktop port records messages.
        (void)message;
        (void)queued;
    }
}
