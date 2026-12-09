# The RP2040 port (BTT SKR Pico). Builds build/rp2040/ports/rp2040/epsilon_rp2040.uf2 for drag-and-drop flashing.
add_executable(epsilon_rp2040
    main.cpp
    rp2040_hal.cpp
)
target_link_libraries(epsilon_rp2040 PRIVATE epsilon_core pico_stdlib pico_rand pico_unique_id)
epsilon_set_compile_options(epsilon_rp2040)
# .uf2, .hex, .bin and a disassembly listing.
pico_add_extra_outputs(epsilon_rp2040)
