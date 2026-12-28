cmake_minimum_required(VERSION 3.20)
project(pyrolinkvr_frame LANGUAGES C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# Ensure the binary finds libpyrowave-shared-0.so sitting next to it in bin/
set(CMAKE_BUILD_RPATH "$ORIGIN")
set(CMAKE_INSTALL_RPATH "$ORIGIN")
set(CMAKE_BUILD_WITH_INSTALL_RPATH TRUE)

find_package(Vulkan REQUIRED)
find_package(PkgConfig REQUIRED)
pkg_check_modules(PULSE REQUIRED IMPORTED_TARGET libpulse)
pkg_check_modules(PULSE_SIMPLE REQUIRED IMPORTED_TARGET libpulse-simple)

set(SODIUM_ROOT "" CACHE PATH "Optional prefix containing include/sodium.h and lib/libsodium.a")
if(SODIUM_ROOT AND EXISTS "${SODIUM_ROOT}/lib/libsodium.a")
    add_library(pyrolink_sodium STATIC IMPORTED)
    set_target_properties(pyrolink_sodium PROPERTIES
        IMPORTED_LOCATION "${SODIUM_ROOT}/lib/libsodium.a"
        INTERFACE_INCLUDE_DIRECTORIES "${SODIUM_ROOT}/include"
        INTERFACE_COMPILE_DEFINITIONS "SODIUM_STATIC=1"
    )
    set(SODIUM_TARGET pyrolink_sodium)
else()
    pkg_check_modules(SODIUM REQUIRED IMPORTED_TARGET libsodium)
    set(SODIUM_TARGET PkgConfig::SODIUM)
endif()

option(PYROLINK_USE_SYSTEM_OPENXR "Link system libopenxr_loader instead of bundled Khronos loader" OFF)
if(PYROLINK_USE_SYSTEM_OPENXR)
    pkg_check_modules(OPENXR REQUIRED IMPORTED_TARGET openxr)
    set(OPENXR_TARGET PkgConfig::OPENXR)
else()
    if(NOT DEFINED OPENXR_SDK_DIR OR NOT EXISTS "${OPENXR_SDK_DIR}/CMakeLists.txt")
        message(FATAL_ERROR "OPENXR_SDK_DIR must point to a Khronos OpenXR-SDK checkout when PYROLINK_USE_SYSTEM_OPENXR=OFF")
    endif()
    set(BUILD_API_LAYERS OFF CACHE BOOL "" FORCE)
    set(BUILD_TESTS OFF CACHE BOOL "" FORCE)
    set(BUILD_CONFORMANCE_TESTS OFF CACHE BOOL "" FORCE)
    set(DYNAMIC_LOADER OFF CACHE BOOL "" FORCE)
    add_subdirectory("${OPENXR_SDK_DIR}" openxr_build EXCLUDE_FROM_ALL)
    set(OPENXR_TARGET openxr_loader)
endif()

set(PYROWAVE_LIB_DIR "${CMAKE_SOURCE_DIR}/../codec/build/stage/pyrowave/out-ninja" CACHE PATH "Dir containing libpyrowave-shared-0.so")
set(PYROWAVE_INCLUDE_DIR "${CMAKE_SOURCE_DIR}/../codec/build/stage/pyrowave" CACHE PATH "Dir containing patched pyrowave.h")

set(REPO_ROOT "${CMAKE_SOURCE_DIR}/..")
set(NATIVE_ROOT "${REPO_ROOT}/client-android/native")

if(NOT EXISTS "${REPO_ROOT}/VERSION")
    message(FATAL_ERROR "Missing ${REPO_ROOT}/VERSION")
endif()
file(STRINGS "${REPO_ROOT}/VERSION" _ver_line LIMIT_COUNT 1)
string(STRIP "${_ver_line}" _ver_line)
if(_ver_line MATCHES "^([0-9]+)\\.([0-9]+)$")
    set(PYROLINKVR_VER_MAJOR "${CMAKE_MATCH_1}")
    set(PYROLINKVR_VER_MINOR "${CMAKE_MATCH_2}")
else()
    message(FATAL_ERROR "Unparseable VERSION file: '${_ver_line}' (expected MAJOR.MINOR)")
endif()

# Core cross-platform C++ sources shared with Android (excluding client_jni.cpp and AAudio backends)
set(SHARED_CLIENT_SOURCES
    "${NATIVE_ROOT}/client_engine.cpp"
    "${NATIVE_ROOT}/log.cpp"
    "${NATIVE_ROOT}/presenter.cpp"
    "${NATIVE_ROOT}/vortex_renderer.cpp"
    "${NATIVE_ROOT}/audio/vortex_audio.cpp"
    "${NATIVE_ROOT}/decode/decode_worker.cpp"
    "${NATIVE_ROOT}/decode/hybrid_video_decoder.cpp"
    "${NATIVE_ROOT}/decode/pyrowave_video_decoder.cpp"
    "${NATIVE_ROOT}/decode/v4l2_video_decoder.cpp"
    "${NATIVE_ROOT}/hud/hud_controller.cpp"
    "${NATIVE_ROOT}/lobby/lobby_presenter.cpp"
    "${NATIVE_ROOT}/net/feedback_sender.cpp"
    "${NATIVE_ROOT}/net/log_uploader.cpp"
    "${NATIVE_ROOT}/openxr/device_traits.cpp"
    "${NATIVE_ROOT}/openxr/xr_input.cpp"
    "${NATIVE_ROOT}/openxr/xr_session.cpp"
    "${NATIVE_ROOT}/openxr/xr_trackers.cpp"
    "${NATIVE_ROOT}/speedtest/speed_test_worker.cpp"
    "${NATIVE_ROOT}/tracking/tracking_uplink.cpp"
    "${NATIVE_ROOT}/transport/transport.cpp"
)

set(LINUX_CLIENT_SOURCES
    main.cpp
    platform_linux.cpp
    audio_player_linux.cpp
    audio_capturer_linux.cpp
    lan_discovery.cpp
    linux_settings.cpp
    linux_lobby_ui.cpp
)

add_executable(pyrolinkvr-frame
    ${SHARED_CLIENT_SOURCES}
    ${LINUX_CLIENT_SOURCES}
)

target_include_directories(pyrolinkvr-frame PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}"
    "${NATIVE_ROOT}"
    "${NATIVE_ROOT}/transport"
    "${NATIVE_ROOT}/audio"
    "${NATIVE_ROOT}/openxr"
    "${NATIVE_ROOT}/tracking"
    "${NATIVE_ROOT}/speedtest"
    "${NATIVE_ROOT}/hud"
    "${NATIVE_ROOT}/lobby"
    "${NATIVE_ROOT}/net"
    "${REPO_ROOT}/protocol/cpp/conformance/generated"
    "${REPO_ROOT}/protocol/cpp/thirdparty/flatbuffers/include"
    "${REPO_ROOT}/streamer/vrbridge"
    "${PYROWAVE_INCLUDE_DIR}"
    "${REPO_ROOT}/codec/build/Granite/third_party/khronos/vulkan-headers/include"
)

if(EXISTS "${REPO_ROOT}/client-android/third_party/openxr/include")
    target_include_directories(pyrolinkvr-frame PRIVATE "${REPO_ROOT}/client-android/third_party/openxr/include")
endif()

target_compile_definitions(pyrolinkvr-frame PRIVATE
    XR_USE_GRAPHICS_API_VULKAN=1
    PYROLINK_NATIVE_LINUX=1
    PYROLINKVR_VER_MAJOR=${PYROLINKVR_VER_MAJOR}
    PYROLINKVR_VER_MINOR=${PYROLINKVR_VER_MINOR}
    PYROLINKVR_VERSION="${_ver_line}"
)

target_link_options(pyrolinkvr-frame PRIVATE -rdynamic)

target_link_libraries(pyrolinkvr-frame PRIVATE
    ${OPENXR_TARGET}
    Vulkan::Vulkan
    PkgConfig::PULSE
    PkgConfig::PULSE_SIMPLE
    ${SODIUM_TARGET}
    "${PYROWAVE_LIB_DIR}/libpyrowave-shared-0.so"
    pthread
    dl
    m
)
