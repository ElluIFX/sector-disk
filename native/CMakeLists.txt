cmake_minimum_required(VERSION 3.24)
project(SectorNative LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_library(Sector.Native SHARED scanner.cpp ntfs_parser.cpp)
target_compile_definitions(Sector.Native PRIVATE SECTOR_NATIVE_EXPORTS UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_compile_options(Sector.Native PRIVATE /W4 /permissive- /EHsc /utf-8)
target_link_options(Sector.Native PRIVATE /guard:cf)
