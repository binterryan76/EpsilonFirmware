# Compile options shared by the core and every port: C++20, warnings, no exceptions and no RTTI.

function(epsilon_set_compile_options target)
    target_compile_features(${target} PRIVATE cxx_std_20)
    if(MSVC)
        # _HAS_EXCEPTIONS=0 keeps the MSVC standard library from using exceptions.
        target_compile_options(${target} PRIVATE /W4 /permissive- /GR- /EHs-c-)
        target_compile_definitions(${target} PRIVATE _HAS_EXCEPTIONS=0)
    else()
        target_compile_options(${target} PRIVATE -Wall -Wextra
            $<$<COMPILE_LANGUAGE:CXX>:-fno-exceptions -fno-rtti>)
    endif()
endfunction()
