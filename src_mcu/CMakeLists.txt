# Epsilon Firmware, MCU side.
#
# One CMake tree builds the portable core (core/) and one port (ports/<EPSILON_PORT>). Use the presets in
# CMakePresets.json:
#   cmake --preset desktop && cmake --build --preset desktop   # desktop DLL that the C# tests load
#   cmake --preset rp2040  && cmake --build --preset rp2040    # .uf2 for RP2040 boards (BTT SKR Pico)
cmake_minimum_required(VERSION 3.25)

set(EPSILON_PORT "desktop" CACHE STRING "Port to build: desktop or rp2040")
set_property(CACHE EPSILON_PORT PROPERTY STRINGS desktop rp2040)

if(EPSILON_PORT STREQUAL "rp2040")
    # The Pico SDK must be imported before project(), because it sets the cross-compiling toolchain.
    if(NOT PICO_SDK_PATH)
        set(PICO_SDK_PATH "${CMAKE_CURRENT_LIST_DIR}/lib/pico-sdk")
    endif()
    if(NOT EXISTS "${PICO_SDK_PATH}/external/pico_sdk_import.cmake")
        message(FATAL_ERROR "The Pico SDK was not found at ${PICO_SDK_PATH}. "
            "Run: git submodule update --init src_mcu/lib/pico-sdk")
    endif()
    include(cmake/PicoExtensionTools.cmake)
    include("${PICO_SDK_PATH}/external/pico_sdk_import.cmake")
endif()

project(EpsilonMcu LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(MSVC)
    # The core is built without exceptions; CMake adds /EHsc by default.
    string(REPLACE "/EHsc" "" CMAKE_CXX_FLAGS "${CMAKE_CXX_FLAGS}")
endif()

if(EPSILON_PORT STREQUAL "rp2040")
    enable_language(ASM)
    pico_sdk_init()
endif()

include(cmake/EpsilonCompileOptions.cmake)

add_subdirectory(core)

if(NOT EXISTS "${CMAKE_CURRENT_LIST_DIR}/ports/${EPSILON_PORT}/CMakeLists.txt")
    message(FATAL_ERROR "Unknown EPSILON_PORT '${EPSILON_PORT}'.")
endif()
add_subdirectory(ports/${EPSILON_PORT})
