cmake_minimum_required(VERSION 3.24)
project(RelaxDeskNative LANGUAGES CXX)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
add_library(RelaxDesk.Native SHARED graphics.cpp hdr_capture.cpp codec.cpp diagnostics.cpp renderer.cpp capture_tests.cpp desktop_color.cpp clipboard_image.cpp displays.cpp quic_datagrams.cpp)
cmake_host_system_information(RESULT windows_sdk QUERY WINDOWS_REGISTRY
    "HKLM/SOFTWARE/Microsoft/Windows Kits/Installed Roots" VALUE KitsRoot10 VIEW 32)
file(GLOB sdk_bin_dirs LIST_DIRECTORIES true "${windows_sdk}/bin/10.*")
list(SORT sdk_bin_dirs COMPARE NATURAL ORDER DESCENDING)
list(TRANSFORM sdk_bin_dirs APPEND "/x64")
find_program(FXC_EXECUTABLE NAMES fxc HINTS ${sdk_bin_dirs} REQUIRED)
set(video_shader_headers)
foreach(stage IN ITEMS vs ps)
    set(header "${CMAKE_CURRENT_BINARY_DIR}/video_${stage}.h")
    add_custom_command(OUTPUT "${header}"
        COMMAND "${FXC_EXECUTABLE}" /nologo /O3 /T "${stage}_5_0" /E "${stage}"
                /Fh "${header}" /Vn "video_${stage}_bytecode" "${CMAKE_CURRENT_SOURCE_DIR}/video_render.hlsl"
        DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/video_render.hlsl" "${FXC_EXECUTABLE}"
        VERBATIM)
    list(APPEND video_shader_headers "${header}")
endforeach()
target_sources(RelaxDesk.Native PRIVATE ${video_shader_headers})
target_include_directories(RelaxDesk.Native PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
target_compile_definitions(RelaxDesk.Native PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_compile_options(RelaxDesk.Native PRIVATE /W4 /EHsc)
target_link_libraries(RelaxDesk.Native PRIVATE d3d11 dxgi d3dcompiler dwmapi mfplat mf mfuuid wmcodecdspuuid ole32 oleaut32 wtsapi32 user32 advapi32 windowscodecs shcore ws2_32 crypt32 windowsapp)
add_executable(RelaxDesk.NativeProbe probe.cpp probe_present.cpp probe_viewport.cpp)
target_compile_definitions(RelaxDesk.NativeProbe PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_link_libraries(RelaxDesk.NativeProbe PRIVATE RelaxDesk.Native user32 gdi32 d3d11 dxgi)
