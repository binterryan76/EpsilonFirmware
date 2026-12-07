# The portable firmware core. It calls the Hal (include/epsilon/hal.hpp), which the port linking it defines.
add_library(epsilon_core STATIC
    src/firmware.cpp
)
target_include_directories(epsilon_core PUBLIC include)
# protocol.def sits in src_mcu itself, so the host can embed the same file.
target_include_directories(epsilon_core PUBLIC "${PROJECT_SOURCE_DIR}")
# The desktop port is a shared library, so the core must be position independent there.
set_target_properties(epsilon_core PROPERTIES POSITION_INDEPENDENT_CODE ON)
epsilon_set_compile_options(epsilon_core)
