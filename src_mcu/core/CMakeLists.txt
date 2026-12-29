# The portable firmware core. It calls the Hal (include/epsilon/hal.hpp), which the port linking it defines.
add_library(epsilon_core STATIC
    src/firmware.cpp
    src/framing.cpp
    src/motion.cpp
    src/schema.cpp
    src/settings.cpp
    src/thermal.cpp
    src/tmc.cpp
)
target_include_directories(epsilon_core PUBLIC include)
# protocol.def sits in src_mcu itself, so the host can embed the same file.
target_include_directories(epsilon_core PUBLIC "${PROJECT_SOURCE_DIR}")
# The desktop port is a shared library, so the core must be position independent there.
set_target_properties(epsilon_core PROPERTIES POSITION_INDEPENDENT_CODE ON)
epsilon_set_compile_options(epsilon_core)

# The schema hash: the first 4 bytes of the SHA-256 of protocol.def's text with '\r' removed, so it doesn't depend
# on line endings. The host (CommunicationSchema.Hash) calculates the same. CMake reconfigures when the file changes.
set(EPSILON_PROTOCOL_DEF "${PROJECT_SOURCE_DIR}/protocol.def")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${EPSILON_PROTOCOL_DEF}")
file(READ "${EPSILON_PROTOCOL_DEF}" _epsilon_protocol_text)
string(REPLACE "\r" "" _epsilon_protocol_text "${_epsilon_protocol_text}")
string(SHA256 _epsilon_protocol_sha256 "${_epsilon_protocol_text}")
string(SUBSTRING "${_epsilon_protocol_sha256}" 0 8 _epsilon_schema_hash)
message(STATUS "Schema hash of protocol.def: 0x${_epsilon_schema_hash}")
target_compile_definitions(epsilon_core PRIVATE EPSILON_SCHEMA_HASH=0x${_epsilon_schema_hash}u)
