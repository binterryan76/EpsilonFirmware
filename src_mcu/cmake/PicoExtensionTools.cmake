# Finds the tools that the Raspberry Pi Pico VS Code extension installs in ~/.pico-sdk (the Arm GNU toolchain,
# Ninja, pioasm and picotool), so the rp2040 preset works from any shell without them on PATH. Anything already
# set (-DPICO_TOOLCHAIN_PATH=..., -Dpicotool_DIR=..., tools on PATH) wins. Included before project().

if(DEFINED ENV{USERPROFILE})
    file(TO_CMAKE_PATH "$ENV{USERPROFILE}" _epsilon_home)
else()
    set(_epsilon_home "$ENV{HOME}")
endif()
set(_epsilon_pico_tools "${_epsilon_home}/.pico-sdk")

if(EXISTS "${_epsilon_pico_tools}")
    # The SDK's own version picks the matching pioasm and picotool.
    include("${PICO_SDK_PATH}/pico_sdk_version.cmake")
    set(_epsilon_sdk_version
        "${PICO_SDK_VERSION_MAJOR}.${PICO_SDK_VERSION_MINOR}.${PICO_SDK_VERSION_REVISION}")

    # Arm GNU toolchain: the newest Arm (not RISC-V) one installed.
    find_program(_epsilon_gcc_on_path arm-none-eabi-gcc)
    if(NOT PICO_TOOLCHAIN_PATH AND NOT DEFINED ENV{PICO_TOOLCHAIN_PATH} AND NOT _epsilon_gcc_on_path)
        file(GLOB _epsilon_toolchains LIST_DIRECTORIES true "${_epsilon_pico_tools}/toolchain/*")
        list(FILTER _epsilon_toolchains EXCLUDE REGEX "RISCV")
        list(SORT _epsilon_toolchains COMPARE NATURAL ORDER DESCENDING)
        if(_epsilon_toolchains)
            list(GET _epsilon_toolchains 0 _epsilon_toolchain)
            set(PICO_TOOLCHAIN_PATH "${_epsilon_toolchain}" CACHE PATH "Arm GNU toolchain")
        endif()
    endif()

    # Ninja, which the rp2040 preset uses as its generator.
    find_program(_epsilon_ninja_on_path ninja)
    if(NOT CMAKE_MAKE_PROGRAM AND NOT _epsilon_ninja_on_path)
        file(GLOB _epsilon_ninjas "${_epsilon_pico_tools}/ninja/*/ninja*")
        list(SORT _epsilon_ninjas COMPARE NATURAL ORDER DESCENDING)
        if(_epsilon_ninjas)
            list(GET _epsilon_ninjas 0 _epsilon_ninja)
            set(CMAKE_MAKE_PROGRAM "${_epsilon_ninja}" CACHE FILEPATH "Ninja")
        endif()
    endif()

    # Prebuilt host tools, so the SDK doesn't download and build them with a native compiler.
    if(NOT pioasm_DIR AND EXISTS "${_epsilon_pico_tools}/tools/${_epsilon_sdk_version}/pioasm")
        set(pioasm_DIR "${_epsilon_pico_tools}/tools/${_epsilon_sdk_version}/pioasm" CACHE PATH "pioasm")
    endif()
    if(NOT picotool_DIR AND EXISTS "${_epsilon_pico_tools}/picotool/${_epsilon_sdk_version}/picotool")
        set(picotool_DIR "${_epsilon_pico_tools}/picotool/${_epsilon_sdk_version}/picotool" CACHE PATH "picotool")
    endif()
endif()
