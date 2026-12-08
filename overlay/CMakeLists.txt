cmake_minimum_required(VERSION 3.20)
project(pyrolinkvr_overlay LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(OPENVR_INCLUDE_DIR "${CMAKE_CURRENT_SOURCE_DIR}/thirdparty/openvr" CACHE PATH "Directory containing openvr.h")

add_library(pyrolinkvr_overlay SHARED
    pyrolinkvr_overlay.cpp
    pyrolinkvr_overlay.h
)

target_include_directories(pyrolinkvr_overlay PRIVATE "${OPENVR_INCLUDE_DIR}")

if(WIN32)
    target_link_libraries(pyrolinkvr_overlay PRIVATE d3d11)
elseif(UNIX AND NOT APPLE)
    target_link_libraries(pyrolinkvr_overlay PRIVATE dl)
    set_target_properties(pyrolinkvr_overlay PROPERTIES BUILD_RPATH "$ORIGIN" INSTALL_RPATH "$ORIGIN")
endif()
