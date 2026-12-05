#ifndef XENON_DISPLAY_SHADERS_H
#define XENON_DISPLAY_SHADERS_H

#include <stdint.h>

// vulkan4xenon's texture.vert and texture.frag (xenon_display_shaders.c, from src/mono/xsdk/v4x_shaders.py).
extern const uint32_t texture_vert_spirv[];
enum { TEXTURE_VERT_SPIRV_BYTES = 888 };
extern const uint32_t texture_frag_spirv[];
enum { TEXTURE_FRAG_SPIRV_BYTES = 556 };

#endif
