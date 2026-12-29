# The RP2040 port (BTT SKR Pico). Builds build/rp2040/ports/rp2040/epsilon_rp2040.uf2 for drag-and-drop flashing.
add_executable(epsilon_rp2040
    main.cpp
    rp2040_hal.cpp
    rp2040_steppers.cpp
    usb_descriptors.c
)
# stepper.pio.h, the PIO program that times each driver's steps.
pico_generate_pio_header(epsilon_rp2040 ${CMAKE_CURRENT_LIST_DIR}/stepper.pio)
# tusb_config.h is found here.
target_include_directories(epsilon_rp2040 PRIVATE ${CMAKE_CURRENT_LIST_DIR})
# The host talks to the board over TinyUSB's CDC directly, not through stdio (which runs TinyUSB from an interrupt).
target_link_libraries(epsilon_rp2040 PRIVATE
    epsilon_core
    pico_stdlib
    pico_rand
    pico_unique_id
    pico_bootrom
    hardware_adc
    hardware_gpio
    hardware_uart
    hardware_pio
    hardware_clocks
    pico_multicore
    pico_flash
    hardware_flash
    tinyusb_device
)
pico_enable_stdio_uart(epsilon_rp2040 0)
pico_enable_stdio_usb(epsilon_rp2040 0)
epsilon_set_compile_options(epsilon_rp2040)
# .uf2, .hex, .bin and a disassembly listing.
pico_add_extra_outputs(epsilon_rp2040)
