# The desktop port: the core as a shared library (epsilon_mcu_desktop.dll / libepsilon_mcu_desktop.so) that
# the C# tests load. EpsilonCore.Tests builds it with `cmake --build --preset desktop` and copies it next to the
# tests, so it is always written to build/desktop/bin, whatever the configuration.
add_library(epsilon_mcu_desktop SHARED
    desktop_board.cpp
)
target_include_directories(epsilon_mcu_desktop PRIVATE .)
target_link_libraries(epsilon_mcu_desktop PRIVATE epsilon_core)
set_target_properties(epsilon_mcu_desktop PROPERTIES
    C_VISIBILITY_PRESET hidden
    CXX_VISIBILITY_PRESET hidden
    # $<1:...> stops multi-configuration generators (Visual Studio) from adding a Release/ or Debug/ folder.
    RUNTIME_OUTPUT_DIRECTORY "$<1:${CMAKE_BINARY_DIR}/bin>"
    LIBRARY_OUTPUT_DIRECTORY "$<1:${CMAKE_BINARY_DIR}/bin>"
)
epsilon_set_compile_options(epsilon_mcu_desktop)
