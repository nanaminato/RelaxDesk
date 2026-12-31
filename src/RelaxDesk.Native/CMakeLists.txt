cmake_minimum_required(VERSION 3.24)
project(RelaxDeskNative LANGUAGES CXX)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

add_library(RelaxDesk.Native SHARED
    graphics.cpp
    hdr_capture.cpp
    codec.cpp
    codec_color.cpp
    codec_encoder.cpp
    codec_decoder.cpp
    diagnostics.cpp
    renderer.cpp
    capture_tests.cpp
    desktop_color.cpp
    clipboard_image.cpp
    displays.cpp
    virtual_display.cpp
    quic_datagrams.cpp
)

cmake_host_system_information(RESULT windows_sdk QUERY WINDOWS_REGISTRY
    "HKLM/SOFTWARE/Microsoft/Windows Kits/Installed Roots" VALUE KitsRoot10 VIEW 32)
file(GLOB sdk_bin_dirs LIST_DIRECTORIES true "${windows_sdk}/bin/10.*")
list(SORT sdk_bin_dirs COMPARE NATURAL ORDER DESCENDING)
list(TRANSFORM sdk_bin_dirs APPEND "/x64")
find_program(FXC_EXECUTABLE NAMES fxc HINTS ${sdk_bin_dirs} REQUIRED)

function(compile_shader source entry profile name flags)
    set(header "${CMAKE_CURRENT_BINARY_DIR}/${name}.h")
    add_custom_command(OUTPUT "${header}"
        COMMAND "${FXC_EXECUTABLE}" /nologo "${flags}" ${ARGN} /T "${profile}" /E "${entry}"
                /Fh "${header}" /Vn "${name}_bytecode" "${CMAKE_CURRENT_SOURCE_DIR}/${source}"
        DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/${source}" "${FXC_EXECUTABLE}"
        VERBATIM)
    target_sources(RelaxDesk.Native PRIVATE "${header}")
endfunction()

foreach(stage IN ITEMS vs ps)
    compile_shader(video_render.hlsl "${stage}" "${stage}_5_0" "video_${stage}" /O3)
    compile_shader(cursor_render.hlsl "${stage}" "${stage}_4_0" "cursor_${stage}" /Ges)
endforeach()
compile_shader(cursor_render.hlsl ps_blend ps_4_0 cursor_blend_ps /Ges)
compile_shader(video_render.hlsl ps ps_5_0 video_ps_arr /O3 /DUSE_TEX_ARRAY=1)
compile_shader(video_render.hlsl ps_hdr ps_5_0 video_hdr_ps /O3)
compile_shader(video_render.hlsl ps_hdr ps_5_0 video_hdr_ps_arr /O3 /DUSE_TEX_ARRAY=1)
compile_shader(video_render.hlsl ps_nv12_to_rgb ps_5_0 video_nv12_rgb_ps /O3)
compile_shader(video_render.hlsl ps_nv12_to_rgb ps_5_0 video_nv12_rgb_arr_ps /O3 /DUSE_TEX_ARRAY=1)
compile_shader(video_render.hlsl ps_scale_rgb ps_5_0 video_scale_rgb_ps /O3)
compile_shader(codec_color.hlsl vs vs_5_0 codec_vs /O3)
compile_shader(codec_color.hlsl ps_encode_y ps_5_0 codec_encode_y /O3)
compile_shader(codec_color.hlsl ps_encode_uv ps_5_0 codec_encode_uv /O3)
compile_shader(codec_color.hlsl ps_decode_bgra ps_5_0 codec_decode_bgra /O3)
compile_shader(codec_color.hlsl ps_decode_bgra ps_5_0 codec_decode_bgra_arr /O3 /DUSE_TEX_ARRAY=1)
compile_shader(desktop_color.hlsl vs vs_4_0 desktop_vs /Ges)
compile_shader(desktop_color.hlsl ps ps_4_0 desktop_ps /Ges)

target_include_directories(RelaxDesk.Native PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
target_compile_definitions(RelaxDesk.Native PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
if(RELAXDESK_VPL_SDK)
    target_sources(RelaxDesk.Native PRIVATE qsv_frames.cpp)
    target_include_directories(RelaxDesk.Native SYSTEM PRIVATE "${RELAXDESK_VPL_SDK}/include/vpl")
    target_link_libraries(RelaxDesk.Native PRIVATE "${RELAXDESK_VPL_SDK}/lib/vpl.lib" cfgmgr32)
    if(RELAXDESK_FFMPEG_SDK)
        target_compile_definitions(RelaxDesk.Native PRIVATE RELAXDESK_FFMPEG_FRAMES)
        target_include_directories(RelaxDesk.Native SYSTEM PRIVATE "${RELAXDESK_FFMPEG_SDK}/include")
    endif()
endif()
option(RELAXDESK_VIDEO_LAB "Enable isolated synthetic video encoder experiments" OFF)
if(RELAXDESK_VIDEO_LAB)
    target_compile_definitions(RelaxDesk.Native PRIVATE RELAXDESK_VIDEO_LAB)
    if(RELAXDESK_QSV_LAB_ROOT)
        target_compile_definitions(RelaxDesk.Native PRIVATE RELAXDESK_QSV_LAB)
        target_sources(RelaxDesk.Native PRIVATE qsv_lab.cpp)
        target_include_directories(RelaxDesk.Native SYSTEM PRIVATE "${RELAXDESK_QSV_LAB_ROOT}/include")
        target_link_libraries(RelaxDesk.Native PRIVATE
            "${RELAXDESK_QSV_LAB_ROOT}/lib/avcodec.lib" "${RELAXDESK_QSV_LAB_ROOT}/lib/avutil.lib")
    endif()
endif()
target_compile_options(RelaxDesk.Native PRIVATE /W4 /EHsc)
target_link_libraries(RelaxDesk.Native PRIVATE
    swdevice d3d11 dxgi dwmapi mfplat mf mfuuid wmcodecdspuuid ole32 oleaut32
    wtsapi32 user32 advapi32 windowscodecs shcore ws2_32 crypt32 windowsapp
)

add_executable(RelaxDesk.NativeProbe
    probe.cpp
    probe_present.cpp
    probe_viewport.cpp
)
target_compile_definitions(RelaxDesk.NativeProbe PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_compile_options(RelaxDesk.NativeProbe PRIVATE /W4 /EHsc)
target_link_libraries(RelaxDesk.NativeProbe PRIVATE RelaxDesk.Native user32 gdi32 d3d11 dxgi)
